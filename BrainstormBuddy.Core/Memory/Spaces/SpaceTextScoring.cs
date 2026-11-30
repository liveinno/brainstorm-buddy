using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>
/// Общий лексический скоринг «текст → пространство» (BB-083 §2): токенизация,
/// русские стоп-слова, разбор <see cref="MemoryProject.AutoMatchRulesJson"/>,
/// встроенные доменные ключевые слова 6 системных сфер жизни и персон/файлы.
/// Используется SpaceRouterService (Слой 1), MemoryAutoRouterService и
/// ProjectInferenceService — чтобы все три считали одним и тем же способом
/// и работали корректно даже при недоступных E5-эмбеддингах.
/// </summary>
internal static class SpaceTextScoring
{
    /// <summary>Разобранные правила авто-сопоставления пространства.</summary>
    internal sealed class AutoMatchRules
    {
        public List<string> Keywords { get; set; } = new();
        public List<string> NegativeKeywords { get; set; } = new();
        public List<string> PeopleNames { get; set; } = new();
        public List<string> WindowTitles { get; set; } = new();
        public List<long> PersonIds { get; set; } = new();
    }

    private sealed class AutoMatchRulesDto
    {
        [JsonPropertyName("keywords")] public List<string>? Keywords { get; set; }
        [JsonPropertyName("negative_keywords")] public List<string>? NegativeKeywords { get; set; }
        [JsonPropertyName("people_names")] public List<string>? PeopleNames { get; set; }
        [JsonPropertyName("window_titles")] public List<string>? WindowTitles { get; set; }
        [JsonPropertyName("person_ids")] public List<long>? PersonIds { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Встроенные доменные ключевые слова для 6 системных сфер жизни — Слой 1
    /// обязан маршрутизировать бытовые вопросы точно даже без E5-эмбеддингов.
    /// Слова в нижнем регистре; сопоставление идёт по токенам и общим стемам.
    /// </summary>
    private static readonly (string Area, string[] Seeds)[] DomainSeeds =
    [
        (SystemLifeAreas.Work, new[]
        {
            "работа", "вакансия", "вакансии", "собеседование", "интервью", "резюме",
            "зарплата", "оффер", "начальник", "коллега", "созвон", "митинг", "дейли",
            "дедлайн", "задача", "проект", "отчёт", "спринт", "коммит", "деплой",
            "код", "баг", "релиз", "заказчик", "клиент", "контракт", "увольнение",
            "переговоры", "презентация", "квартал", "оклад", "исповремени",
        }),
        (SystemLifeAreas.Finance, new[]
        {
            "деньги", "денег", "финансы", "бюджет", "расход", "расходы", "траты",
            "платёж", "платежи", "оплата", "оплатить", "счёт", "карта", "банк",
            "кредит", "ипотека", "долг", "налог", "налоги", "инвестиции", "акции",
            "вклад", "курс", "доллар", "рубль", "руб", "стоимость", "цена",
            "скидка", "кэшбэк", "зарплата", "пенсия", "страховка", "экономия",
            "ушло", "потратил", "потратила",
        }),
        (SystemLifeAreas.Health, new[]
        {
            "здоровье", "врач", "доктор", "клиника", "больница", "анализ", "анализы",
            "обследование", "диагноз", "лекарство", "лекарства", "таблетки",
            "таблетка", "рецепт", "болит", "болезнь", "симптом", "температура",
            "давление", "хирург", "терапевт", "стоматолог", "мрт", "узи",
            "вакцина", "прививка", "белок", "холестерин", "сахар", "диета врача",
            "спорт", "тренировка", "упражнение", "бег", "фитнес",
        }),
        (SystemLifeAreas.Family, new[]
        {
            "семья", "жена", "муж", "мама", "папа", "сын", "дочь", "дочка",
            "ребёнок", "ребенок", "дети", "брат", "сестра", "бабушка", "дедушка",
            "родители", "отношения", "свадьба", "день рождения", "юбилей",
            "подарок", "подруга", "друг", "знакомый", "сосед", "школа",
            "родительское", "воспитание",
        }),
        (SystemLifeAreas.Household, new[]
        {
            "дом", "квартира", "ремонт", "уборка", "готовка", "готовить", "рецепт",
            "еда", "ужин", "обед", "завтрак", "продукты", "магазин", "покупки",
            "быт", "посуда", "стирка", "сантехник", "электрик", "мебель", "икея",
            "коммуналка", "квитанция", "управляющая", "дача", "огород", "машина",
            "авто", "бензин", "страховка авто", "суп", "борщ", "купить продукты",
        }),
        (SystemLifeAreas.Learning, new[]
        {
            "обучение", "учёба", "учеба", "курс", "курсы", "книга", "книги",
            "статья", "читать", "изучать", "экзамен", "сертификат", "туториал",
            "tutorial", "идея", "идеи", "блог", "написать", "исследование",
            "язык", "английский", "практика", "лекция", "видеоурок", "нейросеть",
            "pet project", "хобби", "мастер-класс",
        }),
    ];

    /// <summary>Общие русские служебные слова — не информативны для маршрута
    /// и для обучения AutoMatchRules. Дополняет QueryText.IsStopWord
    /// (тот ориентирован на поисковый шум).</summary>
    private static readonly HashSet<string> RouterStopWords = new(StringComparer.Ordinal)
    {
        "и", "в", "на", "с", "по", "за", "к", "о", "об", "у", "из", "от", "до",
        "для", "как", "что", "это", "эта", "этот", "эти", "так", "но", "а",
        "не", "нет", "да", "же", "ли", "бы", "то", "все", "всё", "его", "её",
        "их", "мы", "вы", "он", "она", "они", "мне", "мой", "моя", "мои", "мое",
        "мои", "наш", "наша", "наши", "ваш", "ваша", "твой", "твоя", "себя",
        "когда", "где", "куда", "откуда", "почему", "зачем", "сколько", "какой",
        "какая", "какие", "какое", "какого", "каком", "кто", "чей", "который",
        "которая", "которые", "которое", "был", "была", "было", "были", "есть",
        "был", "будет", "буду", "будешь", "сейчас", "тут", "там", "здесь",
        "меня", "тебя", "нас", "вас", "уже", "ещё", "еще", "только", "очень",
        "можно", "нужно", "надо", "можешь", "может", "быть", "бы", "или",
        "если", "тоже", "также", "потом", "сегодня", "вчера", "завтра",
        "месяце", "неделе", "году", "год", "месяц", "неделя", "день",
        "this", "the", "a", "an", "is", "are", "was", "were", "be", "been",
        "in", "on", "at", "to", "for", "of", "with", "by", "from", "about",
        "what", "how", "when", "where", "who", "which", "that", "it", "i",
        "you", "we", "they", "he", "she", "my", "your", "our", "their", "me",
        "us", "them", "him", "her", "do", "does", "did", "have", "has", "had",
        "покажи", "расскажи", "скажи", "напиши", "сделай", "дай", "посмотри",
        "проверь", "найди", "узнай", "объясни", "подскажи", "помоги",
        "дела", "дело", "делам", "делах", "приветствую", "здорово", "погнали",
        "чем", "чего", "чём", "ну", "давай", "давайте", "ладно", "хорошо",
        "понял", "поняла", "понятно", "ясно", "ага", "угу", "ок", "окей",
        "спасибо", "благодарю", "привет", "здравствуй", "здравствуйте",
        "продолжай", "дальше", "кстати", "вообще", "короче", "типа",
        "всмысле", "kinda", "actually", "isolated", "прошу",
    };

    /// <summary>Токены запроса: lowercase, не-буквы/цифры как разделители.</summary>
    internal static List<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        var normalized = QueryText.NormalizeForPhrase(text);
        return normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>Информативные токены (без стоп-слов, длина ≥ 2). Если фильтр
    /// всё вычистил — возвращаем исходные токены (деградация, не пустота).</summary>
    internal static List<string> InformativeTokens(string? text)
    {
        var tokens = Tokenize(text);
        var informative = tokens
            .Where(t => t.Length >= 2 && !IsRouterStopWord(t) && !QueryText.IsStopWord(t))
            .ToList();
        return informative.Count > 0 ? informative : tokens;
    }

    /// <summary>Стоп-слово для роутера/авто-обучения (широкий список + поисковый).</summary>
    internal static bool IsRouterStopWord(string word) =>
        RouterStopWords.Contains(word) || QueryText.IsStopWord(word);

    /// <summary>Токен совпадает с ключевым словом: точно или общим стемом.</summary>
    internal static bool TokenMatches(string token, string keyword)
    {
        if (string.Equals(token, keyword, StringComparison.Ordinal)) return true;
        return QueryText.SharesStem(token, keyword);
    }

    /// <summary>Сколько ключевых слов из списка матчится токенами текста.</summary>
    internal static int CountKeywordHits(IReadOnlyList<string> tokens, IEnumerable<string> keywords)
    {
        var hits = 0;
        foreach (var kw in keywords)
        {
            var kwNorm = QueryText.NormalizeForPhrase(kw);
            if (string.IsNullOrEmpty(kwNorm)) continue;
            var kwTokens = kwNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matched = kwTokens.Length > 0 && kwTokens.All(kwTok =>
                tokens.Any(t => TokenMatches(t, kwTok)));
            if (matched) hits++;
        }
        return hits;
    }

    /// <summary>Доменные семена для пространства: по <see cref="MemoryProject.Kind"/>
    /// + имени (пользовательская сфера с каноническим именем получает семена
    /// даже без IsSystemArea).</summary>
    internal static string[]? DomainSeedsFor(MemoryProject p)
    {
        foreach (var (area, seeds) in DomainSeeds)
            if (string.Equals(area, p.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                return seeds;
        return null;
    }

    /// <summary>Разобрать AutoMatchRulesJson; битый JSON → пустые правила.</summary>
    internal static AutoMatchRules ParseRules(string? json)
    {
        var rules = new AutoMatchRules();
        if (string.IsNullOrWhiteSpace(json)) return rules;
        try
        {
            var dto = JsonSerializer.Deserialize<AutoMatchRulesDto>(json, JsonOpts);
            if (dto == null) return rules;
            rules.Keywords = Clean(dto.Keywords);
            rules.NegativeKeywords = Clean(dto.NegativeKeywords);
            rules.PeopleNames = Clean(dto.PeopleNames);
            rules.WindowTitles = Clean(dto.WindowTitles);
            rules.PersonIds = dto.PersonIds ?? new List<long>();
        }
        catch (JsonException) { /* битые правила не должны ломать роутер */ }
        return rules;
    }

    private static List<string> Clean(List<string>? list) =>
        list?.Where(s => !string.IsNullOrWhiteSpace(s))
              .Select(s => s.Trim())
              .ToList() ?? new List<string>();

    /// <summary>Сериализовать правила обратно в AutoMatchRulesJson.</summary>
    internal static string SerializeRules(AutoMatchRules rules) =>
        JsonSerializer.Serialize(new
        {
            keywords = rules.Keywords,
            negative_keywords = rules.NegativeKeywords,
            people_names = rules.PeopleNames,
            window_titles = rules.WindowTitles,
            person_ids = rules.PersonIds,
        }, JsonOpts);

    /// <summary>Извлечь до <paramref name="maxCount"/> информативных ключевых
    /// слов из реплики для обучения правил (RecordManualCorrection).</summary>
    internal static List<string> ExtractLearnedKeywords(string utterance, int maxCount = 6)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var tok in InformativeTokens(utterance))
        {
            if (tok.Length < 3) continue;
            if (seen.Add(tok)) result.Add(tok);
            if (result.Count >= maxCount) break;
        }
        return result;
    }

    /// <summary>Добавить слово в список правил без дублей (OrdinalIgnoreCase).</summary>
    internal static bool AddUnique(List<string> list, string word)
    {
        if (string.IsNullOrWhiteSpace(word)) return false;
        if (list.Any(x => string.Equals(x, word, StringComparison.OrdinalIgnoreCase)))
            return false;
        list.Add(word);
        return true;
    }
}
