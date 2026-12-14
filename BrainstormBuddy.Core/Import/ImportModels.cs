using System.ComponentModel;
using System.Runtime.CompilerServices;
using BrainstormBuddy.Memory;

namespace BrainstormBuddy.Core.Import;

/// <summary>Источник импорта диалогов (BB-085).</summary>
public enum ImportSourceKind
{
    /// <summary>Экспорт ChatGPT: conversations.json или zip-архив экспорта.</summary>
    ChatGpt,
    /// <summary>Экспорт Claude (claude.ai): conversations.json или zip-архив.</summary>
    Claude,
    /// <summary>Локальные сессии Codex CLI/Desktop: ~/.codex/sessions/**/*.jsonl.</summary>
    Codex,
    /// <summary>Локальные сессии Claude Code: ~/.claude/projects/**/*.jsonl.</summary>
    ClaudeCode,
    /// <summary>Локальные сессии OMP: ~/.omp/agent/sessions/**/*.jsonl.</summary>
    Omp,
    /// <summary>Открытая вкладка браузера через Browser Relay (веб-чаты).</summary>
    Browser
}

/// <summary>Режим импорта: куда уходят выбранные диалоги.</summary>
public enum ImportMode
{
    /// <summary>Архив тредов: диалоги → встречи/треды в выбранном пространстве.
    /// 0 вызовов LLM, 0 токенов.</summary>
    ThreadArchive,
    /// <summary>Выжимка фактов в Память: тред сохраняется (provenance) + батч-экстракция
    /// фактов/решений/людей через LLM с дедупликацией по содержимому.</summary>
    MemoryFacts,
    /// <summary>Извлечь стиль и правила в Playbook пространства: LLM анализирует примеры
    /// диалогов и предлагает markdown-дополнение. Применение — только после
    /// предпросмотра (<see cref="ImportResult.PlaybookProposal"/>).</summary>
    PlaybookStyle
}

/// <summary>Одна реплика импортируемого диалога.</summary>
public sealed record ImportedMessage(
    /// <summary>Сырая роль источника: user|assistant|developer|toolResult|…</summary>
    string Role,
    /// <summary>Текст реплики (объединённые text-части).</summary>
    string Text,
    /// <summary>Время реплики из источника (null — неизвестно).</summary>
    DateTime? TimestampUtc = null)
{
    /// <summary>true — реплика от пользователя (user, а не assistant/system/tool).</summary>
    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    /// <summary>true — реплика от ассистента/модели.</summary>
    public bool IsAssistant => string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Один импортируемый диалог/тред.</summary>
public sealed class ImportedConversation
{
    /// <summary>Вид источника.</summary>
    public ImportSourceKind Source { get; set; }
    /// <summary>Провайдер источника для ключа дедупа и UI: "chatgpt" | "claude" |
    /// "codex" | "claudecode" | "omp" | "qwen" | "deepseek" | "perplexity" |
    /// "gemini" | "chatgpt-web" | "claude-web" | "browser".</summary>
    public string Provider { get; set; } = "";
    /// <summary>Стабильный id диалога в источнике (uuid файла/url). Глобально
    /// уникален вместе с <see cref="Provider"/> — дедуп строится по этой паре.</summary>
    public string ExternalId { get; set; } = "";
    /// <summary>Название диалога из источника (может быть пустым → title из
    /// первой реплики пользователя).</summary>
    public string Title { get; set; } = "";
    /// <summary>Реплики в хронологическом порядке.</summary>
    public List<ImportedMessage> Messages { get; set; } = new();
    /// <summary>Время начала диалога из источника.</summary>
    public DateTime? StartedAtUtc { get; set; }
    /// <summary>Время последней реплики.</summary>
    public DateTime? EndedAtUtc { get; set; }
    /// <summary>Путь к файлу-источнику (для локальных импортов).</summary>
    public string? SourceFile { get; set; }
    /// <summary>URL вкладки (для импорта из браузера).</summary>
    public string? SourceUrl { get; set; }
    /// <summary>Необязательные предупреждения парсинга (пропущенные записи и пр.).</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>Суммарный объём текста реплик.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int TotalChars
    {
        get
        {
            var n = 0;
            foreach (var m in Messages) n += m.Text?.Length ?? 0;
            return n;
        }
    }

    /// <summary>Ключ дедупликации: provider + external_id.</summary>
    public string DedupKey => ImportDedupIndex.Key(Provider, ExternalId);
}

/// <summary>Строка превью диалога на шаге 2 мастера (двусторонний биндинг чекбокса).</summary>
public sealed class ImportPreviewItem : INotifyPropertyChanged
{
    private bool _selected = true;
    private bool _alreadyImported;

    /// <summary>Разобранный диалог (для браузера — часто «ленивый», без реплик).</summary>
    public required ImportedConversation Conversation { get; init; }

    /// <summary>Выбран для импорта. Автоматически снимается с уже импортированных.</summary>
    public bool Selected
    {
        get => _selected;
        set { if (_selected != value) { _selected = value; OnChanged(); } }
    }

    /// <summary>Диалог уже импортирован ранее (external_id есть в индексе дедупа).</summary>
    public bool AlreadyImported
    {
        get => _alreadyImported;
        set
        {
            _alreadyImported = value;
            if (value) _selected = false;
            OnChanged();
            OnChanged(nameof(Badge));
            OnChanged(nameof(Selected));
        }
    }

    /// <summary>Заголовок диалога для строки превью.</summary>
    public string Title => Conversation.Title;
    /// <summary>Имя источника для колонки превью.</summary>
    public string SourceLabel => Conversation.Provider;

    /// <summary>Бейдж «Уже импортирован».</summary>
    public string Badge => AlreadyImported ? "Уже импортирован" : "";

    /// <summary>Строка даты превью.</summary>
    public string DateLabel => (Conversation.StartedAtUtc ?? Conversation.EndedAtUtc)
        ?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "";

    /// <summary>Число реплик (0 — ленивый диалог, реплики дочитаются при импорте).</summary>
    public int MessageCount => Conversation.Messages.Count;

    /// <summary>Единая строка метаданных: «chatgpt · 12 реплик · 12.11.2026 14:30».</summary>
    public string MetaLabel => $"{SourceLabel} · {MessageCount} реплик · {DateLabel}";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Точка прогресса импорта (IProgress&lt;ImportProgress&gt;).</summary>
public sealed record ImportProgress(
    /// <summary>Стадия: "import" | "facts" | "playbook" | "item" | "done" | "error".
    /// "item" — завершённый диалог, детали в <see cref="Item"/>.</summary>
    string Stage,
    /// <summary>Завершённых диалогов (0..Total). На старте диалога — ещё без него
    /// (pos-1): бар показывает только реально завершённую работу.</summary>
    int Current,
    /// <summary>Всего элементов.</summary>
    int Total,
    /// <summary>Краткое описание текущей работы (локализовано через UiText).</summary>
    string Message,
    /// <summary>Внешний id текущего диалога (null между элементами).</summary>
    string? ExternalId = null,
    /// <summary>true — активная операция с неизвестной длительностью (запрос к LLM,
    /// ленивая загрузка реплик); UI показывает индетерминированный бар и игнорирует
    /// Current/Total до следующего детерминированного отчёта.</summary>
    bool Indeterminate = false,
    /// <summary>Итог обработанного диалога — только при Stage="item".</summary>
    ImportItemReport? Item = null);

/// <summary>Исход обработки одного диалога (этап "item" прогресса).</summary>
public enum ImportItemStatus
{
    /// <summary>Тред создан (и в режиме фактов — экстракция отработала).</summary>
    Imported,
    /// <summary>Пропущен: external_id уже в индексе дедупа.</summary>
    Duplicate,
    /// <summary>Пропущен: 0 реплик после парсинга/загрузки.</summary>
    Empty,
    /// <summary>Диалог не импортирован — ошибка обработки.</summary>
    Error,
    /// <summary>Прогон остановлен, пока диалог был в работе.</summary>
    Canceled
}

/// <summary>Исход одного извлечённого факта (режим MemoryFacts).</summary>
public enum ImportFactStatus
{
    /// <summary>Записан в память.</summary>
    Saved,
    /// <summary>Отброшен дедупликацией по нормализованному тексту в рамках сферы.</summary>
    Duplicate,
    /// <summary>Отклонён: после нормализации короче 4 символов.</summary>
    Invalid,
    /// <summary>Не сохранён: хранилище вернуло ошибку.</summary>
    StorageError
}

/// <summary>Один факт диалога с исходом сохранения (UI-отчёт шага 3 мастера).
/// Предназначен только для показа в окне: в логи/файлы факты не пишутся.</summary>
public sealed record ImportFactReport(
    /// <summary>Текст факта (как вернул экстрактор).</summary>
    string Content,
    /// <summary>Тип факта из экстрактора (decision|preference|…).</summary>
    string Type,
    /// <summary>Итог сохранения.</summary>
    ImportFactStatus Status,
    /// <summary>Ошибка хранилища — только при StorageError.</summary>
    string? Error = null);

/// <summary>Сводка по одному обработанному диалогу (этап "item" прогресса).</summary>
public sealed record ImportItemReport(
    /// <summary>External id диалога.</summary>
    string ExternalId,
    /// <summary>Заголовок диалога.</summary>
    string Title,
    /// <summary>Итог диалога.</summary>
    ImportItemStatus Status,
    /// <summary>Сохранено фактов (режим MemoryFacts).</summary>
    int FactsSaved = 0,
    /// <summary>Фактов-дубликатов по содержимому.</summary>
    int FactsDuplicates = 0,
    /// <summary>Отклонено невалидных фактов.</summary>
    int FactsInvalid = 0,
    /// <summary>Фактов не сохранено из-за ошибок хранилища.</summary>
    int FactsStorageErrors = 0,
    /// <summary>Факты диалога с исходами (null — режим без фактов либо список пуст).</summary>
    IReadOnlyList<ImportFactReport>? Facts = null,
    /// <summary>Ошибка: диалог Error — причина; Imported — неудача экстракции
    /// при сохранённом треде (частичная неудача).</summary>
    string? Error = null,
    /// <summary>true — диалог учтён в образце стиля (PlaybookStyle): тред и
    /// факты не создавались, «сохранён» — неверная формулировка.</summary>
    bool PlaybookSampled = false);

/// <summary>Итог прогона импорта.</summary>
public sealed class ImportResult
{
    /// <summary>Импортировано диалогов (тредов создано / фактовых прогонов).</summary>
    public int Imported { get; set; }
    /// <summary>Пропущено по external_id (повторный импорт того же источника).</summary>
    public int SkippedDuplicates { get; set; }
    /// <summary>Пропущено пустых диалогов (0 реплик после парсинга).</summary>
    public int SkippedEmpty { get; set; }
    /// <summary>Сохранено фактов в память (режим MemoryFacts).</summary>
    public int FactsSaved { get; set; }
    /// <summary>Пропущено фактов-дубликатов по содержимому (режим MemoryFacts).</summary>
    public int FactsDuplicates { get; set; }
    /// <summary>Отклонено невалидных фактов (режим MemoryFacts).</summary>
    public int FactsInvalid { get; set; }
    /// <summary>Фактов не сохранено из-за ошибок хранилища (режим MemoryFacts).</summary>
    public int FactsStorageErrors { get; set; }
    /// <summary>Поэлементный отчёт: итог каждого диалога и его фактов
    /// (для UI и тестов; в логи не пишется).</summary>
    public List<ImportItemReport> ItemReports { get; } = new();
    /// <summary>Ошибок по диалогам (продолжали дальше — они в Errors).</summary>
    public int Errors { get; set; }
    /// <summary>Импорт остановлен пользователем до конца списка.</summary>
    public bool Canceled { get; set; }
    /// <summary>Предложение дополнения Playbook (режим PlaybookStyle, null — не
    /// удалось сгенерировать). Применяется отдельным вызовом после предпросмотра.</summary>
    public string? PlaybookProposal { get; set; }
    /// <summary>Текущий Playbook целевого пространства на момент генерации
    /// (для diff-предпросмотра в мастере).</summary>
    public string? ExistingPlaybookMarkdown { get; set; }
    /// <summary>Ид пространства, куда предложено применить PlaybookProposal.</summary>
    public long? PlaybookProjectId { get; set; }
    /// <summary>Подписи ошибок по диалогам: "external_id: текст".</summary>
    public List<string> ErrorDetails { get; } = new();
    /// <summary>Суммарный расход токенов по usage провайдера (0 — режим без LLM
    /// или usage не сообщён).</summary>
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
}

/// <summary>Факт-кандидат, возвращаемый LLM-экстрактором режима MemoryFacts.</summary>
public sealed record ImportFactCandidate(
    /// <summary>Текст факта.</summary>
    string Content,
    /// <summary>Тип: decision|action_item|fact|preference|constraint|deadline|
    /// open_question|risk|idea|correction|person_fact|project_fact.</summary>
    string Type,
    /// <summary>Важность 0..1.</summary>
    double Importance,
    /// <summary>Уверенность 0..1.</summary>
    double Confidence,
    /// <summary>Человек, к которому относится факт (person_fact), либо null.</summary>
    string? Person = null,
    /// <summary>Сфера факта (имя пространства из LLM); null — без подсказки.</summary>
    string? Space = null,
    /// <summary>Статус факта: active|pending|superseded|invalidated; null — active.</summary>
    string? Status = null);

/// <summary>Параметры прогона импорта.</summary>
public sealed class ImportOptions
{
    /// <summary>Режим импорта.</summary>
    public ImportMode Mode { get; set; } = ImportMode.ThreadArchive;
    /// <summary>Целевое пространство (null — без пространства/глобальный скоуп).</summary>
    public long? ProjectId { get; set; }
    /// <summary>Переимпортировать диалоги, уже есть в индексе дедупа (пересоздаст
    /// треды и добавит новые external-записи; старые треды не удаляются).</summary>
    public bool ReimportExisting { get; set; }
    /// <summary>Колбек загрузки реплик для «ленивых» превью (браузерные цели):
    /// вызывается, когда у выбранного диалога Messages пуст. null — диалог
    /// считается пустым и пропускается.</summary>
    public Func<ImportedConversation, CancellationToken, Task<ImportedConversation?>>?
        ConversationLoader { get; set; }
    /// <summary>Внешний экстрактор фактов (режим MemoryFacts): перебивает встроенный
    /// LLM-промпт через IApiClient. Тесты инжектят сюда мок.</summary>
    public Func<ImportedConversation, CancellationToken, Task<IReadOnlyList<ImportFactCandidate>>>?
        FactExtractor { get; set; }
    /// <summary>Внешний генератор Playbook-предложения (режим PlaybookStyle):
    /// вход — (пример диалогов уже урезан до MaxPlaybookSampleChars, текущий
    /// playbook), выход — markdown-дополнение. null → встроенный вызов IApiClient.</summary>
    public Func<string, string, CancellationToken, Task<string?>>? PlaybookExtractor { get; set; }
    /// <summary>Скоуп сохраняемых фактов: true — в выбранное пространство
    /// (ScopeType=Project), false — Global.</summary>
    public bool FactsToProjectScope { get; set; } = true;
    /// <summary>Максимум фактов на диалог (лимит ответа экстрактора).</summary>
    public int MaxFactsPerConversation { get; set; } = 20;
    /// <summary>Символов контекста на один вызов экстрактора (режимы 2/3).</summary>
    public int MaxExtractionChars { get; set; } = 24000;
    /// <summary>Диалогов-образцов в вызов извлечения стиля (режим 3).</summary>
    public int MaxPlaybookConversations { get; set; } = 8;
    /// <summary>Суммарный бюджет символов образцов для режима 3.</summary>
    public int MaxPlaybookSampleChars { get; set; } = 60000;
    /// <summary>Лимит сообщений на диалог (срез с конца — берём свежий хвост;
    /// 0 = без лимита).</summary>
    public int MaxMessagesPerConversation { get; set; } = 0;
}

/// <summary>Найденный локальный источник (автообнаружение каталогов CLI-агентов).</summary>
public sealed record LocalSourceDescriptor(
    ImportSourceKind Kind,
    /// <summary>Абсолютный путь (файл или папка).</summary>
    string Path,
    /// <summary>Человекочитаемое имя для UI («Codex — ~/.codex/sessions»).</summary>
    string DisplayName,
    /// <summary>Число найденных файлов-сессий (оценка, 0 — пусто/неизвестно).</summary>
    int SessionCount);

/// <summary>Цель импорта из браузера: открытая вкладка с веб-чатом.</summary>
public sealed record BrowserConversationTarget(
    /// <summary>Id вкладки Browser Relay.</summary>
    string TabId,
    /// <summary>URL вкладки.</summary>
    string Url,
    /// <summary>Заголовок вкладки.</summary>
    string Title,
    /// <summary>Ключ провайдера для дедупа: qwen|deepseek|perplexity|gemini|
    /// chatgpt-web|claude-web|browser.</summary>
    string ProviderId,
    /// <summary>Отображаемое имя провайдера («Qwen», «DeepSeek»…).</summary>
    string ProviderLabel);
