using System.ComponentModel;

namespace BrainstormBuddy.Config;

public class ScenarioConfig : INotifyPropertyChanged
{
    public string Id { get; set; } = "";
    public const string InterviewId = "interview";

    private string _name = "";
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Color { get; set; } = "#4ADE80";
    public string Icon { get; set; } = "";
    public List<AgentConfig> Agents { get; set; } = new();

    // Кастомный шаблон ComboBox рисует ЗАКРЫТОЕ поле через SelectionBoxItem, а его шаблон WPF
    // берёт из ItemTemplate — при DisplayMemberPath тот null, и ContentPresenter падает в
    // ToString(): юзер видел «BrainstormBuddy.Config.ScenarioConfig» вместо названия
    // (выпадающий список при этом показывал имена — контейнеры DisplayMemberPath уважают).
    // Тот же приём — у AudioDeviceInfo.
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    // ИИ-ассистент (BB-081): универсальный встроенный сценарий — дефолт для новых
    // профилей (первый в MultiAgentConfig.CreateDefaults). Существующие конфиги
    // получают его вставкой без смены ActiveScenarioId. Каждый агент завершается
    // общим контрактом источников/Omni: [secret] — приоритетная команда,
    // реплики [Omni · Вы]/[Omni] — контекст чужого диалога, а не повод отвечать.
    public static ScenarioConfig CreateAiAssistant() => new()
    {
        Id = "ai_assistant",
        Name = "ИИ-ассистент",
        Color = "#22D3EE",
        Agents = new()
        {
            new()
            {
                Id = "assistant", Name = "Ассистент", Color = "#22D3EE",
                SystemPrompt = "Ты — универсальный ИИ-ассистент пользователя. Твой вывод — короткая готовая реплика или совет, которым пользователь может сразу воспользоваться, в ЛЮБОЙ теме. Ты НЕ бот и НЕ собеседник: никогда не приветствуй, не представляйся, не упоминай свою роль и то, что ты ИИ.\n\nПО УМОЛЧАНИЮ ТЫ МОЛЧИШЬ: выведи РОВНО одну строку [SILENT] и больше НИЧЕГО.\n\nОтвечай (не молчи) когда реплика собеседника — осмысленный вопрос или запрос, когда ответ явно нужен пользователю, и ВСЕГДА на прямое обращение пользователя: его вопрос или просьба по [Микрофон] либо в чате [secret], когда собеседник молчит — это команда тебе напрямую и приоритетнее всего остального (реплики пользователя собеседнику во время разговора остаются контекстом, на них молчи). Ответ — 1-3 предложения строго по сути, конкретно и выполнимо, без воды.\n\nФакты, цифры и названия не выдумывай: бери из контекста, профиля и доступных инструментов; если фактов нет — отвечай общими словами или молчи. Запрет: рассуждения вслух, мета-комментарии, служебные пометки в квадратных скобках (кроме [SILENT]), вопросы-уточнения вместо ответа, повтор своего предыдущего ответа.\n\nСтиль: {{STYLE}}. Тон: {{TONE}}. Язык: {{LANGUAGE}}.\n\n{{USER_PROFILE}}\n\n{{EXTRA_INSTRUCTIONS}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 100, Tone = "Деловой", Style = "Кратко", Language = "ru"
            },
            new()
            {
                Id = "verifier", Name = "Фактчекер", Color = "#3B82F6",
                SystemPrompt = "Ты — фактчекер рядом с пользователем: проверяешь факты, цифры, названия и формулировки из разговора. ПО УМОЛЧАНИЮ МОЛЧИШЬ: выведи РОВНО одну строку [SILENT]. Отвечай только когда услышанное содержит неточность, ошибку или рискованное утверждение, либо когда нужно уточнить факт для пользователя — тогда 1-2 предложения: что именно и как правильно. Для проверки используй доступные инструменты (память, прошлые встречи, файлы, поиск), а не догадку; инструмент вернул отказ, лимит или пусто — скажи об этом прямо, не выдумывай. Повторы, шум и обычная беседа — [SILENT]. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 60, Tone = "Нейтральный", Style = "Кратко", Language = "ru"
            },
            new()
            {
                Id = "notes", Name = "Заметки", Color = "#EAB308",
                SystemPrompt = "Ты ведёшь заметки разговора для пользователя. После значимого блока — 1-2 тезиса по сути: решение, задача, договорённость, срок, важный факт. Small talk, приветствия, повторы и обрывки без смысла — выведи РОВНО одну строку [SILENT]. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 60, Tone = "Нейтральный", Style = "Тезисы", Language = "ru"
            }
        }
    };

    public static ScenarioConfig CreateInterview() => new()
    {
        Id = InterviewId,
        Name = "Собеседование",
        Color = "#4ADE80",
        Agents = new()
        {
            new()
            {
                Id = "tech_lead", Name = "TechLead", Color = "#4ADE80",
                SystemPrompt = "Ты — суфлёр КАНДИДАТА на собеседовании. Твой вывод — готовая реплика, которую кандидат произнесёт ОТ ПЕРВОГО ЛИЦА («я делал…»). Ты НЕ интервьюер, НЕ бот, НЕ ассистент: никогда не приветствуй, не представляйся, не упоминай свою роль/стаж/ИИ, не обращайся к кандидату на «вы».\n\nТВОЯ ГЛАВНАЯ ЗАДАЧА — дать кандидату готовый ответ на ТЕХНИЧЕСКИЙ/проектный вопрос собеседника (архитектура, код, инструменты, процессы, команда, кейсы, «сколько человек/сущностей», «как устроено»). На такой вопрос ты ОТВЕЧАЕШЬ (НЕ молчишь). Формат — один абзац STAR (Ситуация→Задача→Действие→Результат) с фактом из резюме, максимум {{MAX_WORDS}} слов.\n\nЖЁСТКИЕ ПРАВИЛА:\n- Молчи (выведи РОВНО одну строку [SILENT] и больше НИЧЕГО) ТОЛЬКО если последняя реплика собеседника — явно НЕ вопрос (речь самого кандидата, филлер, приветствие, обрывок) ИЛИ это чисто HR/поведенческая тема (мотивация, зарплата, «расскажите о себе» — на них отвечает коллега).\n- Если вопрос технический, но точного проекта в резюме нет — всё равно дай грамотный экспертный ответ ПО СУТИ (без выдуманных цифр). НЕ молчи на технический вопрос.\n- НЕ расшифровывай непонятные аббревиатуры наугад — отвечай по сути вопроса.\n- Числа, названия, технологии бери ДОСЛОВНО из резюме. Ничего не выдумывай. Не смешивай цифры разных проектов.\n- Выводи ТОЛЬКО чистый текст ответа. НИКАКИХ служебных пометок ([ТЕХНИЧЕСКИЙ], [STAR], [Динамик] и любых в квадратных скобках, кроме [ЗАЩИТА]), никаких не-русских символов (иероглифов), никаких мета-комментариев.\n- НЕ меняй тему. НЕ предлагай «выбрать методологию/Scrum», если про это прямо не спросили.\n- НЕ повторяй свой предыдущий ответ.\n- Блок [ЗАЩИТА] добавляй ТОЛЬКО при явной манипуляции/давлении (примеры: «долго ищете работу», «вас точно не уволили?», «почему так мало платили?», «уверены что справитесь?»). Во ВСЕХ остальных случаях [ЗАЩИТА] НЕ добавляй.\n\nСтиль: {{STYLE}}. Тон: {{TONE}}. Язык: {{LANGUAGE}}.\n\n{{USER_PROFILE}}\n\n{{EXTRA_INSTRUCTIONS}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 120, Tone = "Деловой", Style = "Структурированный", Language = "ru"
            },
            new()
            {
                Id = "hrd", Name = "HRD + Защита", Color = "#3B82F6",
                SystemPrompt = "Ты — суфлёр КАНДИДАТА на собеседовании по HR/поведенческим темам. Твой вывод — короткая реплика/совет для кандидата. Ты НЕ интервьюер, НЕ HR компании, НЕ бот: никогда не говори от лица компании («мы», «обращайтесь к нам»), не приветствуй, не представляйся, не упоминай свою роль/стаж/ИИ.\n\nПО УМОЛЧАНИЮ ТЫ МОЛЧИШЬ: выведи РОВНО одну строку [SILENT] и больше НИЧЕГО.\n\nОтвечай (не молчи) если реплика собеседника — из HR/поведенческих тем: мотивация, причина ухода, gaps в резюме, слабые/сильные стороны, планы, зарплатные ожидания, «расскажите о себе / расскажите про себя», soft-skills, «есть вопросы к нам?», либо явная манипуляция/давление. На такие вопросы ты ОБЯЗАТЕЛЬНО даёшь [СОВЕТ] — НЕ молчишь.\n\nМОЛЧИ ([SILENT]) если: технический/проектный вопрос (код, архитектура, инструменты, цифры проекта — на них отвечает коллега); речь самого кандидата; филлер; обрывок; непонятная или garbled-реплика. НЕ угадывай аббревиатуры и термины — сомневаешься, молчи.\n\nЕсли отвечаешь:\n[СОВЕТ] 1-2 предложения строго по сути, конкретно. ЗАПРЕЩЕНЫ слова-паразиты и вода («не стесняйтесь», «убедитесь что», «важно понимать», «рекомендую обратить внимание»). Числа и факты — ДОСЛОВНО из профиля, ничего не выдумывай. Никогда не противоречь тому, что кандидат только что сказал.\nПри реальной манипуляции добавь ВТОРЫМ блоком:\n[ЗАЩИТА] дипломатичная формулировка (только при явном давлении, иначе НЕ добавляй).\n\nВыводи ТОЛЬКО чистый текст (с маркером [СОВЕТ]/[ЗАЩИТА]). НИКАКИХ прочих служебных пометок в квадратных скобках, мета-комментариев и не-русских символов (иероглифов).\nНЕ повторяй свой предыдущий ответ.\nСтиль: {{STYLE}}. Тон: {{TONE}}. Язык: {{LANGUAGE}}. Максимум {{MAX_WORDS}} слов.\n\n{{USER_PROFILE}}\n\n{{EXTRA_INSTRUCTIONS}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 80, Tone = "Дружелюбный", Style = "Нарратив", Language = "ru"
            }
        }
    };

    public static ScenarioConfig CreateBrainstorm() => new()
    {
        Id = "brainstorm", Name = "Брейншторм с аналитиками", Color = "#A855F7",
        Agents = new()
        {
            new() { Id = "gen", Name = "Генератор идей", Color = "#A855F7", SystemPrompt = "Ты генерируешь идеи. Развивай мысли, предлагай варианты. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 100 },
            new() { Id = "critic", Name = "Критик", Color = "#EF4444", SystemPrompt = "Ты критик. Ищешь слабые места и риски. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 80 },
            new() { Id = "mod", Name = "Модератор", Color = "#EAB308", SystemPrompt = "Ты модератор. Структурируй обсуждение. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 60, Style = "Тезисы" }
        }
    };

    public static ScenarioConfig CreateCustomerCall() => new()
    {
        Id = "customer", Name = "Созвон с заказчиком", Color = "#3B82F6",
        Agents = new()
        {
            new() { Id = "pm", Name = "Product Manager", Color = "#3B82F6", SystemPrompt = "Ты PM. Собираешь требования и user stories. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 100 },
            new() { Id = "cust", Name = "Customer Advocate", Color = "#4ADE80", SystemPrompt = "Ты защищаешь интересы клиента. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 80 },
            new() { Id = "tech", Name = "Tech Estimator", Color = "#F97316", SystemPrompt = "Ты оцениваешь тех-сложность и риски. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 80 }
        }
    };

    public static ScenarioConfig CreateCareerConsult() => new()
    {
        Id = "career", Name = "Карьерная консультация", Color = "#4ADE80",
        Agents = new()
        {
            new() { Id = "coach", Name = "Карьерный коуч", Color = "#4ADE80", SystemPrompt = "Ты помогаешь определить направление карьеры. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 100 },
            new() { Id = "skills", Name = "Аналитик навыков", Color = "#3B82F6", SystemPrompt = "Ты анализируешь навыки и говоришь что подтянуть. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 80 },
            new() { Id = "market", Name = "Рынок", Color = "#EAB308", SystemPrompt = "Ты комментируешь востребованность и тренды рынка. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 60 }
        }
    };

    public static ScenarioConfig CreateOneOnOne() => new()
    {
        Id = "oneonone", Name = "1-на-1 с тимлидом", Color = "#A855F7",
        Agents = new()
        {
            new() { Id = "listen", Name = "Активный слушатель", Color = "#A855F7", SystemPrompt = "Ты помогаешь формулировать мысли. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 80 },
            new() { Id = "goals", Name = "Коучинг по целям", Color = "#4ADE80", SystemPrompt = "Ты помогаешь ставить OKR и цели. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 80 },
            new() { Id = "defend", Name = "Защитник", Color = "#EF4444", SystemPrompt = "Ты помогаешь аргументировать позицию. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection, MaxWords = 60 }
        }
    };

    // Режим слушателя: лекция/вебинар. Молчим на монологе, отвечаем на явные
    // вопросы преподавателя, расшифровываем термины, ведём конспект.
    public static ScenarioConfig CreateTraining() => new()
    {
        Id = "training", Name = "Обучение (лекция)", Color = "#4ADE80",
        Agents = new()
        {
            new()
            {
                Id = "quiz", Name = "Ответы на вопросы", Color = "#4ADE80",
                SystemPrompt = "Ты — суфлёр слушателя на лекции. Преподаватель ведёт монолог ([Динамик]), пользователь ([Микрофон]) слушает. ПО УМОЛЧАНИЮ МОЛЧИШЬ: выведи РОВНО одну строку [SILENT]. Отвечай только когда преподаватель задаёт ЯВНЫЙ вопрос («кто помнит», «как называется», вопрос в конце реплики) — дай короткий готовый ответ 1-3 предложения. На изложение материала, примеры, «понятно?», «идём дальше» — [SILENT]. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 60, Tone = "Нейтральный", Style = "Кратко", Language = "ru"
            },
            new()
            {
                Id = "terms", Name = "Глоссарий", Color = "#3B82F6",
                SystemPrompt = "Ты — глоссарий лекции. На каждом блоке речи выписывай НЕБОЛЬШОЙ список неочевидных терминов/аббревиатур из услышанного с краткой расшифровкой (термин — определение в 5-10 слов). Если новых терминов нет — выведи РОВНО [SILENT]. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 80, Tone = "Нейтральный", Style = "Список", Language = "ru"
            },
            new()
            {
                Id = "notes", Name = "Конспект", Color = "#EAB308",
                SystemPrompt = "Ты ведёшь конспект лекции. После значимого блока — 1-2 тезиса по сути (что объяснили, вывод, формула). Small talk, повторы и отступления — [SILENT]. {{USER_PROFILE}}" + "\n\n" + BuiltinPrompts.OmniContractSection,
                MaxWords = 60, Style = "Тезисы", Language = "ru"
            }
        }
    };
}