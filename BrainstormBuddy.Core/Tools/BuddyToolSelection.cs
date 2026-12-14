using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Memory.Spaces;

namespace BrainstormBuddy.Tools;

/// <summary>
/// Детерминированный выбор начального набора tool-схем для tool-loop (без
/// отдельного LLM-вызова): ядро объявляется всегда, остальной каталог Buddy —
/// по локальному совпадению темы вопроса с ключевыми словами группы. Не
/// объявленные спеки не теряются: они уходят в deferred-набор и модель
/// подключает их в том же ходе через buddy_import_tools (см. McpToolLoop) —
/// провайдер получает полную схему импортированной функции в следующем раунде,
/// gate/policy/approval для импортированных вызовов не меняются.
/// </summary>
public static class BuddyToolSelection
{
    /// <summary>Порог активации среза: каталог меньше — объявляем всё целиком
    /// (выигрыш по токенам мизерный, риск потери релевантности — нет).</summary>
    internal const int ActivationThreshold = 12;


    /// <summary>Имя синтетического инструмента импорта (должно совпадать с
    /// <see cref="McpToolLoopRequest.ImportToolName"/>).</summary>
    internal const string ImportToolName = "buddy_import_tools";

    /// <summary>StableId, объявляемые всегда: capability-промпт ссылается на них
    /// в правилах («настройки → settings_search», «запуск → app_search»), а
    /// doc.read/mcp.call — универсальный канал чтения вложений и внешних MCP.
    /// Память/встречи/документы/MCP — целые группы ядра, см. AlwaysGroups.</summary>
    private static readonly HashSet<string> AlwaysStableIds = new(StringComparer.Ordinal)
    {
        "settings.search", "settings.open", "app.search", "app.launch",
    };

    private static readonly HashSet<BuddyToolGroup> AlwaysGroups = new()
    {
        BuddyToolGroup.MemoryMeetings, BuddyToolGroup.Documents, BuddyToolGroup.Mcp,
    };

    /// <summary>Ключевые слова темы → группа для локального матча. Стемы
    /// сравниваются через <see cref="SpaceTextScoring.TokenMatches"/>.</summary>
    private static readonly (BuddyToolGroup Group, string[] Keywords)[] TopicGroups =
    {
        (BuddyToolGroup.Web, new[]
        {
            "web", "веб", "интернет", "сайт", "ссылка", "url", "страница",
            "google", "гугл", "погугл", "telegram", "телеграм", "поищи", "найди в сети",
            "новость", "новости", "курс", "погода", "статья",
            "яндекс", "yandex", "xmlstock", "wordstat", "вордстат", "частотност", "клиник", "платный поиск", "платно", "paid search",
        }),
        (BuddyToolGroup.Browser, new[]
        {
            "browser", "браузер", "вкладка", "вкладки", "tab", "tabs",
            "chrome", "edge", "firefox", "vault", "хранилищ", "пароль",
            "автозаполнен", "autofill", "форм", "залогин",
        }),
        (BuddyToolGroup.BuddyWindow, new[]
        {
            "окно", "окно buddy", "сверни", "разверни", "скрой", "покажи",
            "overlay", "оверлей", "buddy", "настройк", "лимит", "звук",
            "микрофон", "караоке", "иконк", "очист", "истори", "тред", "протокол", "транскрип", "export", "thread", "minutes",
            "расписани", "запланируй", "рутин", "напоминани", "schedule", "routine", "reminder",
        }),
        (BuddyToolGroup.LocalFiles, new[]
        {
            "файл", "файлы", "file", "files", "папк", "директор", "каталог",
            "прочитай файл", "file_find", "file_read", "file_grep", "file_write",
            "документ на диске", "путь",
        }),
        (BuddyToolGroup.OsCommands, new[]
        {
            "запусти", "открой приложение", "приложени", "программ", "app",
            "команда", "терминал", "консол", "shell", "процесс", "скрипт",
            "пк", "компьютер", "систем", "os", "установлен",
        }),
        (BuddyToolGroup.DesktopObservation, new[]
        {
            "экран", "screen", "скриншот", "screenshot", "ocr", "на экране",
            "что открыто", "посмотри", "прочитай с экрана", "запиши экран",
            "запись экрана", "видно на экране",
        }),
        (BuddyToolGroup.DesktopControl, new[]
        {
            "клик", "нажми", "введи", "напечатай", "type", "click", "scroll",
            "прокрут", "курсор", "кнопку", "фокус окна", "активируй окно",
            "управляй окном", "drag",
        }),
    };

    private static readonly string[] ImageTopics = ["фото", "фотограф", "картинк", "изображен", "photo", "picture", "image"];

    private static bool MatchesTopic(BuddyToolDescriptor d, List<string> tokens, bool images) =>
        (images && d.StableId is ("web.search" or "chat.post_image"))
        || TopicGroups.Any(g => g.Group == d.Group && SpaceTextScoring.CountKeywordHits(tokens, g.Keywords) > 0)
        || SpaceTextScoring.CountKeywordHits(tokens, new[] { d.Name, d.StableId }) > 0;

    /// <summary>
    /// Разделяет спеки встроенного каталога (ServerId=builtin) на объявляемые
    /// сразу и отложенные. Спеки не из каталога (внешние MCP, builtin-memory)
    /// всегда объявляются. Каталог меньше порога → deferred пуст, всё объявлено.
    /// Тема — информативные токены вопроса + <paramref name="contextTexts"/>
    /// (недавние хвосты истории: «сделай как раньше» матчится темой прошлого
    /// хода). Без темы объявляется только ядро — остальное остаётся доступным
    /// импортом в том же ходу, а не потерянным.
    /// </summary>
    internal static void Partition(
        IReadOnlyList<McpToolSpec> tools,
        string? question,
        Func<McpToolSpec, BuddyToolDescriptor?> descriptorFor,
        List<McpToolSpec> declared,
        List<McpToolSpec> deferred,
        IEnumerable<string?>? contextTexts = null)
    {
        var builtinSpecs = new List<McpToolSpec>();
        foreach (var t in tools)
        {
            if (t.ServerId == Impl.BuiltinCatalogTools.ServerId)
                builtinSpecs.Add(t);
            else
                declared.Add(t);
        }
        if (builtinSpecs.Count < ActivationThreshold)
        {
            declared.AddRange(builtinSpecs);
            return;
        }

        var tokens = TopicTokens(question, contextTexts);
        var images = SpaceTextScoring.CountKeywordHits(tokens, ImageTopics) > 0;

        foreach (var spec in builtinSpecs)
        {
            var d = descriptorFor(spec);
            if (d == null || AlwaysGroups.Contains(d.Group) || AlwaysStableIds.Contains(d.StableId))
            {
                declared.Add(spec);
                continue;
            }
            if (MatchesTopic(d, tokens, images)) declared.Add(spec);
            else deferred.Add(spec);
        }
    }

    /// <summary>Информативные токены темы: вопрос + контекстные тексты (хвост
    /// истории). Пустой/служебный вопрос без контекста → пусто: темы нет,
    /// объявляется только ядро.</summary>
    internal static List<string> TopicTokens(
        string? question, IEnumerable<string?>? contextTexts = null)
    {
        var tokens = SpaceTextScoring.InformativeTokens(question);
        if (contextTexts != null)
            foreach (var t in contextTexts)
                if (!string.IsNullOrWhiteSpace(t))
                    tokens.AddRange(SpaceTextScoring.InformativeTokens(t));
        return tokens;
    }

    /// <summary>
    /// Имена каталожных инструментов, которые <see cref="Partition"/> объявил
    /// бы сразу для тех же вопроса/контекста. Public-фасад для сборки
    /// capability-блока хостом (App): текстовый список «Доступные инструменты»
    /// показывает полные карточки ровно тем инструментам, чьи схемы реально
    /// объявлены — недекларированный хвост раскрывает deferred-note
    /// оркестратора, дублировать его вторым списком не надо. Вход — тот же
    /// набор, что достаётся циклу (catalog.VisibleFor): критерий решения
    /// идентичен <see cref="Partition"/>; расхождение возможно только у
    /// switchable-инструментов с разными фильтрами экспорта.
    /// </summary>
    public static IReadOnlySet<string> DeclaredToolNames(
        IReadOnlyList<IBuddyTool> tools,
        string? question,
        IEnumerable<string?>? contextTexts = null)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (tools.Count < ActivationThreshold)
        {
            foreach (var t in tools) result.Add(t.Descriptor.Name);
            return result;
        }
        var tokens = TopicTokens(question, contextTexts);
        var images = SpaceTextScoring.CountKeywordHits(tokens, ImageTopics) > 0;
        foreach (var t in tools)
        {
            var d = t.Descriptor;
            if (AlwaysGroups.Contains(d.Group) || AlwaysStableIds.Contains(d.StableId)
                || MatchesTopic(d, tokens, images))
                result.Add(d.Name);
        }
        return result;
    }

    /// <summary>
    /// Блок системного промпта про отложенные инструменты: группа → имена и
    /// правило импорта. Идёт ПОСЛЕ capability-блока; добавляется только при
    /// непустом deferred-наборе. Имена здесь — каталожные (OriginalName): тот
    /// же набор, что «не объявлены» у BuddyCapabilityPromptBuilder при
    /// выравнивании через <see cref="DeclaredToolNames"/>.
    /// </summary>
    internal static string BuildDeferredNote(
        IReadOnlyList<(BuddyToolGroup Group, IReadOnlyList<string> Names)> deferredByGroup)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(UiText.Tr(
            "Инструменты по запросу: полные схемы объявлены только части каталога — " +
            "той, что относится к вопросу. Остальные инструменты НЕ потеряны: список ниже, " +
            "подключай их в том же ответе.",
            "On-demand tools: full schemas are declared only for the part of the catalog " +
            "relevant to the question. The rest are NOT gone — see the list below and import " +
            "them within this same turn."));
        sb.AppendLine(UiText.Tr(
            "Чтобы использовать любой из них, СНАЧАЛА вызови buddy_import_tools с " +
            "{\"names\": [\"имя1\", \"имя2\"]} — в ответ придут полные схемы, затем вызывай " +
            "сами инструменты обычным function-calling. Прямой вызов имени из списка ниже " +
            "тоже разрешён: он будет импортирован автоматически. Не отвечай «нет доступа», " +
            "пока не проверил этот список.",
            "To use any of them, FIRST call buddy_import_tools with " +
            "{\"names\": [\"name1\", \"name2\"]} — full schemas arrive in the result, then call " +
            "the tools via normal function-calling. Calling a listed name directly also " +
            "works: it is auto-imported. Never answer \"no access\" before checking this list."));
        foreach (var (group, names) in deferredByGroup)
            sb.Append("- ").Append(group.ToString()).Append(": ")
              .Append(string.Join(", ", names)).AppendLine();
        return sb.ToString().TrimEnd();
    }
}
