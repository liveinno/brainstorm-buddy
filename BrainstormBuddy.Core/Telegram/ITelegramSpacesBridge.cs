namespace BrainstormBuddy.Telegram;

/// <summary>
/// Вариант пространства для меню /space в Telegram-боте (BB-083).
/// <param name="ProjectId">Id проекта/сферы из mem_project; null — только для нейтрального «Общего чата» (если хост отдаёт его отдельной строкой).</param>
/// <param name="Name">Отображаемое имя пространства (то же, что в UI-меню оверлея).</param>
/// <param name="Kind">"project" | "life_area" (или "general" для нейтрального чата).</param>
/// <param name="IsIsolated">Изолированное (NDA) пространство — подсвечивается замком, авто-роутер его обходит.</param>
/// <param name="ThreadCount">Число тредов в пространстве (бейдж и анти-шум фильтр пустых сфер).</param>
/// <param name="IsActive">Пространство сейчас активно — кнопка помечается ✅.</param>
/// <param name="WorkspacePath">Полный путь рабочей папки пространства (корень; треды — внутри threads\).</param>
public sealed record TelegramSpaceChoice(
    long? ProjectId,
    string Name,
    string Kind,
    bool IsIsolated,
    int ThreadCount,
    bool IsActive,
    string? WorkspacePath = null);

/// <summary>
/// Снимок активного пространства и треда для /space и /status.
/// </summary>
/// <param name="ProjectId">Id активного пространства; null — нейтральный «Общий чат».</param>
/// <param name="Name">Имя активного пространства («Общий чат» при null ProjectId).</param>
/// <param name="RoutingMode">"auto" (Авто) | "pinned" (Закреплено).</param>
/// <param name="ThreadTitle">Заголовок активного треда, если известен.</param>
/// <param name="PinnedGoal">Закреплённая цель треда (PinnedGoalMarkdown), если задана.</param>
/// <param name="WorkspacePath">Полный путь рабочей папки пространства (корень).</param>
/// <param name="ThreadWorkspacePath">Полный путь рабочей папки активного треда (…\threads\&lt;journal id&gt;).</param>
public sealed record TelegramActiveSpaceStatus(
    long? ProjectId,
    string Name,
    string RoutingMode,
    string? ThreadTitle,
    string? PinnedGoal,
    string? WorkspacePath = null,
    string? ThreadWorkspacePath = null);

/// <summary>
/// Краткая карточка треда/встречи для команды /threads.
/// </summary>
/// <param name="MeetingId">Id треда (mem_meeting.id).</param>
/// <param name="Title">Заголовок треда.</param>
/// <param name="ProjectId">Пространство треда; null — «Общий чат».</param>
/// <param name="SpaceName">Имя пространства треда.</param>
/// <param name="StartedUtc">Время начала треда (UTC).</param>
/// <param name="Preview">Короткое превью (первые реплики) — для подписи в списке.</param>
/// <param name="WorkspacePath">Полный путь рабочей папки треда (…\threads\&lt;journal id&gt;).</param>
public sealed record TelegramThreadSummary(
    long MeetingId,
    string Title,
    long? ProjectId,
    string SpaceName,
    DateTime StartedUtc,
    string Preview,
    string? WorkspacePath = null);

/// <summary>
/// Мост между <see cref="TelegramBotService"/> (Core) и пространствами/тредами Buddy (BB-083).
/// Чистый Core-контракт без WPF-зависимостей: реализацию подключает хост (App.Telegram.cs,
/// Wave 2) через свойство <see cref="TelegramBotService.Spaces"/>. Все методы работают
/// поверх MemoryStore/тредов и не трогают контекст основного LLM напрямую.
/// </summary>
public interface ITelegramSpacesBridge
{
    /// <summary>
    /// Список пространств для кнопок /space: активные проекты + непустые сферы жизни
    /// (+ опционально строка «Общий чат» с ProjectId=null). Пустые life_area могут
    /// быть опущены хостом или будут скрыты ботом по ThreadCount==0.
    /// </summary>
    Task<IReadOnlyList<TelegramSpaceChoice>> ListSpacesAsync(CancellationToken ct = default);

    /// <summary>Текущее активное пространство, режим маршрутизации и активный тред.</summary>
    Task<TelegramActiveSpaceStatus> GetActiveSpaceStatusAsync(CancellationToken ct = default);

    /// <summary>
    /// Переключить активное пространство и/или режим маршрутизации.
    /// <paramref name="projectId"/> null → «Общий чат»; <paramref name="routingMode"/> —
    /// "auto" | "pinned" (ручной выбор пространства обычно означает "pinned" — решает хост).
    /// Возвращает новый снимок активного пространства.
    /// </summary>
    Task<TelegramActiveSpaceStatus> SelectSpaceAsync(
        long? projectId, string routingMode, CancellationToken ct = default);

    /// <summary>
    /// Создать чистый новый тред в указанном пространстве (<paramref name="projectId"/> null →
    /// пространство из активного контекста/«Общий чат») и сделать его активным.
    /// </summary>
    Task<TelegramThreadSummary> CreateNewThreadAsync(long? projectId, CancellationToken ct = default);

    /// <summary>
    /// Недавние треды пространства (<paramref name="projectId"/> null → по всем/общему контексту;
    /// до <paramref name="limit"/> штук, новые первыми) для команды /threads.
    /// </summary>
    Task<IReadOnlyList<TelegramThreadSummary>> ListRecentThreadsAsync(
        long? projectId, int limit = 8, CancellationToken ct = default);

    /// <summary>
    /// Вернуться в прошлый тред (LoadThread): восстановить историю и привязку пространства,
    /// сделать тред активным. null — тред не найден.
    /// </summary>
    Task<TelegramThreadSummary?> SwitchToThreadAsync(long meetingId, CancellationToken ct = default);
}
