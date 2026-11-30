using System.Text;
using BrainstormBuddy.Ai;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>
/// Сборка промпт-блоков Пространства/Треда (BB-083 §1.1/§1.4):
/// <c>&lt;space_playbook&gt;</c> — правила ассистента пространства
/// (<see cref="MemoryProject.PlaybookMarkdown"/> + опционально AGENTS.md/SPACE.md
/// из <see cref="MemoryProject.WorkspacePath"/>, суммарный лимит ~4000 символов);
/// <c>&lt;thread_goal&gt;</c> — закреплённая «Цель треда»
/// (<see cref="MemoryMeeting.PinnedGoalMarkdown"/>), удерживает модель в фокусе.
/// Плюс оценка заполнения контекстного окна для подсказки «сжать в чистый тред».
/// Всё синхронно и без сетевых вызовов; недоступные файлы тихо пропускаются.
/// </summary>
public static class SpacePromptBuilder
{
    /// <summary>Суммарный лимит текста playbook (поле + файлы из WorkspacePath).</summary>
    public const int MaxPlaybookChars = 4000;

    /// <summary>Порог заполнения контекста для мягкой подсказки компактификации.</summary>
    public const double SuggestCompactionAtRatio = 0.65;

    /// <summary>Имена файлов playbook в рабочей папке пространства (по приоритету).</summary>
    private static readonly string[] WorkspacePlaybookFiles = { "AGENTS.md", "SPACE.md" };

    /// <summary>
    /// &lt;space_playbook&gt;-блок для системного контекста. Объединяет
    /// PlaybookMarkdown и (если задан WorkspacePath) содержимое AGENTS.md/SPACE.md
    /// рабочей папки; суммарный объём ограничен <see cref="MaxPlaybookChars"/>.
    /// Пустой результат — в пространстве нет правил и файлов.
    /// </summary>
    public static string BuildPlaybookBlock(MemoryProject? project)
    {
        if (project == null) return "";
        var body = CollectPlaybookText(project);
        if (body.Length == 0) return "";
        return $"<space_playbook>\n{body}\n</space_playbook>";
    }

    /// <summary>
    /// &lt;thread_goal&gt;-блок из закреплённой цели треда. Пустой результат —
    /// цель не закреплена.
    /// </summary>
    public static string BuildThreadGoalBlock(MemoryMeeting? meeting)
    {
        var goal = meeting?.PinnedGoalMarkdown?.Trim() ?? "";
        return goal.Length == 0 ? "" : $"<thread_goal>\n{goal}\n</thread_goal>";
    }

    /// <summary>
    /// Оба блока (playbook + goal) одной строкой для подклейки к системному
    /// контексту. Порядок: сначала правила пространства, затем цель треда.
    /// Пустой результат — подклеивать нечего.
    /// </summary>
    public static string BuildSpaceContext(MemoryProject? project, MemoryMeeting? meeting)
    {
        var sb = new StringBuilder();
        var playbook = BuildPlaybookBlock(project);
        if (playbook.Length > 0) sb.Append(playbook).Append('\n');
        var goal = BuildThreadGoalBlock(meeting);
        if (goal.Length > 0) sb.Append(goal);
        return sb.ToString();
    }

    /// <summary>
    /// Оценка заполнения контекстного окна модели (0..1): текст истории +
    /// примерный размер системного контекста ≈ tokens = chars/4.
    /// Используется UI для индикатора и мягкой подсказки компактификации
    /// (~65–70 %). Неточная оценка — для UX-подсказки, не для лимитов запроса.
    /// </summary>
    public static double EstimateContextFillRatio(IReadOnlyList<ChatMessage>? history,
        int approxSystemChars, int modelContextTokens = 64000)
    {
        if (modelContextTokens <= 0) return 0;
        long chars = Math.Max(0, approxSystemChars);
        if (history != null)
            foreach (var m in history)
                chars += (m?.Content?.Length ?? 0) + 8; // роль + разметка сообщения
        var ratio = (chars / 4.0) / modelContextTokens;
        return Math.Clamp(ratio, 0.0, 1.0);
    }

    /// <summary>Пора предложить «Сжать в чистый тред» (порог 65 %).</summary>
    public static bool ShouldSuggestCompaction(double fillRatio)
        => fillRatio >= SuggestCompactionAtRatio;

    /// <summary>
    /// Текст playbook пространства: поле PlaybookMarkdown + файлы
    /// AGENTS.md/SPACE.md из WorkspacePath. Каждый файл читается best-effort,
    /// сумма режется по MaxPlaybookChars (хвост отбрасывается, целостность
    /// заголовков не гарантируем — лимит жёсткий для токен-бюджета).
    /// </summary>
    private static string CollectPlaybookText(MemoryProject project)
    {
        var sb = new StringBuilder(MaxPlaybookChars);

        void AppendPart(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(text.Trim());
            if (sb.Length > MaxPlaybookChars)
                sb.Length = MaxPlaybookChars;
        }

        AppendPart(project.PlaybookMarkdown);

        var ws = project.WorkspacePath;
        if (!string.IsNullOrWhiteSpace(ws) && sb.Length < MaxPlaybookChars)
        {
            foreach (var name in WorkspacePlaybookFiles)
            {
                if (sb.Length >= MaxPlaybookChars) break;
                try
                {
                    var path = Path.Combine(ws, name);
                    if (File.Exists(path))
                        AppendPart(File.ReadAllText(path));
                }
                catch { /* папка недоступна/файл занят — playbook без него */ }
            }
        }
        return sb.ToString();
    }
}
