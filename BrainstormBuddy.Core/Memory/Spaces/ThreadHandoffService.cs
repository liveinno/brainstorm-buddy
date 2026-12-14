using System.Text;
using System.Text.Json;
using BrainstormBuddy.Transcription;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>
/// Результат Compact Handoff: новый чистый тред (ребёнок архивного),
/// сгенерированная выжимка и готовое seed-сообщение ассистента для начала
/// контекста нового треда.
/// </summary>
public sealed record ThreadHandoffResult(
    MemoryMeeting NewMeeting,
    string SummaryMarkdown,
    string SeedAssistantMessage);

/// <summary>
/// «Сжать в чистый тред» / Compact Handoff (BB-083 §1.4): одним запросом к LLM
/// генерирует структурированную выжимку (15–25 строк: Цель, Что решено, Открытые
/// вопросы, Файлы и пути, Следующий шаг), закрывает текущий длинный тред в архив
/// и открывает новый чистый тред-наследник в том же Пространстве с выжимкой в
/// начале контекста. Старый тред не изменяется и остаётся доступным для поиска
/// и просмотра. При недоступной/пустой LLM — детерминированная заготовка
/// выжимки (сжатие не отменяется, пользователь не теряет ход).
/// </summary>
/// <summary>Этапы Compact Handoff для прогресс-индикатора UI.</summary>
public enum ThreadHandoffStage { Collecting, Summarizing, CreatingThread }

public static class ThreadHandoffService
{
    /// <summary>Лимит текста транскрипта в промпте (хвост важнее начала).</summary>
    public const int MaxTranscriptChars = 24000;

    /// <summary>
    /// Сжать <paramref name="source"/>-тред в чистый тред-наследник.
    /// <paramref name="summarizeAsync"/> — делегат одного LLM-запроса
    /// (промпт → ответ); передаётся снаружи, чтобы сервис не знал о транспорте.
    /// <paramref name="transcript"/> — реплики треда (MeetingJournalLine из
    /// журнала). Закреплённая цель берётся из source.PinnedGoalMarkdown.
    /// </summary>
    public static async Task<ThreadHandoffResult> CompactToCleanThreadAsync(
        IMemoryStore store,
        Func<string, CancellationToken, Task<string>> summarizeAsync,
        MemoryMeeting source,
        IReadOnlyList<MeetingJournalLine>? transcript,
        CancellationToken ct = default,
        Action<ThreadHandoffStage>? onStage = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(summarizeAsync);
        ArgumentNullException.ThrowIfNull(source);
        if (source.Id <= 0)
            throw new ArgumentException("Исходный тред должен быть сохранён в сторе (Id > 0).", nameof(source));

        var goal = source.PinnedGoalMarkdown?.Trim() ?? "";
        var prompt = BuildSummaryPrompt(transcript, goal);

        onStage?.Invoke(ThreadHandoffStage.Summarizing);
        string? summary = null;
        try
        {
            summary = await summarizeAsync(prompt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* LLM/сеть недоступна → чистый fallback, сжатие не блокируем */ }

        var summaryMarkdown = string.IsNullOrWhiteSpace(summary)
            ? BuildFallbackSummary(transcript, goal)
            : summary.Trim();

        onStage?.Invoke(ThreadHandoffStage.CreatingThread);
        var child = new MemoryMeeting
        {
            Title = NewThreadTitle(source, goal),
            ProjectId = source.ProjectId,
            StartedAtUtc = DateTime.UtcNow,
            MemoryMode = source.MemoryMode,
            UseMemory = source.UseMemory,
            WriteMemory = source.WriteMemory,
            ThreadKind = "chat",
            PinnedGoalMarkdown = goal,
            ParentThreadId = source.Id,
            SpaceRoutingMode = source.SpaceRoutingMode,
            JournalPath = AllocateJournalPath(source.JournalPath),
        };
        child.Id = store.UpsertMeeting(child);
        // Активность пространства: наследник продолжает работу в том же space.
        if (child.ProjectId.HasValue)
            await store.TouchProjectActivityAsync(child.ProjectId.Value, null, ct)
                .ConfigureAwait(false);

        var seed = $"🗂 Свежий старт — контекст перенесён из архивного треда " +
                   $"(id {source.Id}).\n\n{summaryMarkdown}";
        TrySeedJournal(child, seed);
        return new ThreadHandoffResult(child, summaryMarkdown, seed);
    }

    /// <summary>
    /// Промпт единственного LLM-запроса: сжать диалог в структурированную
    /// русскоязычную выжимку 15–25 строк. Public — UI/тесты могут показать или
    /// проверить, что именно уходит в модель.
    /// </summary>
    public static string BuildSummaryPrompt(IReadOnlyList<MeetingJournalLine>? transcript,
        string? pinnedGoalMarkdown)
    {
        var sb = new StringBuilder();
        sb.Append("""
            Сожми этот диалог в компактную выжимку для переноса контекста в новый чистый тред.
            Ответ — строго markdown на русском, 15–25 строк, без вводных слов и пояснений:

            **Цель:** ...
            **Что решено:**
            - ...
            **Открытые вопросы:**
            - ...
            **Файлы и пути:**
            - ...
            **Следующий шаг:** ...

            Сохраняй все точные цифры, имена, пути файлов, договорённости и сроки.
            Если раздел пуст — оставь заголовок с «—». Не выдумывай факты.
            """);
        sb.Append("\n\n");
        var goal = pinnedGoalMarkdown?.Trim() ?? "";
        if (goal.Length > 0)
            sb.Append("Закреплённая цель треда: ").Append(goal).Append("\n\n");
        sb.Append("Диалог:\n").Append(FormatTranscriptForPrompt(transcript));
        return sb.ToString();
    }

    /// <summary>
    /// Детерминированный fallback-выжимка: LLM недоступна/вернула пусто —
    /// каркас разделов + последняя пользовательская реплика как следующий шаг.
    /// </summary>
    public static string BuildFallbackSummary(IReadOnlyList<MeetingJournalLine>? transcript,
        string? pinnedGoalMarkdown)
    {
        var goal = pinnedGoalMarkdown?.Trim() ?? "";
        var lastUser = LastUserText(transcript);
        var nextStep = lastUser.Length > 0
            ? $"Продолжить с последнего сообщения: «{lastUser}»."
            : "Продолжить диалог в новом треде.";

        var sb = new StringBuilder();
        sb.Append("**Цель:** ").Append(goal.Length > 0 ? goal : "—").Append('\n');
        sb.Append("**Что решено:**\n- —\n");
        sb.Append("**Открытые вопросы:**\n- —\n");
        sb.Append("**Файлы и пути:**\n- —\n");
        sb.Append("**Следующий шаг:** ").Append(nextStep).Append('\n');
        sb.Append("\n_(Выжимка сформирована локально: модель была недоступна; подробности — в архивном треде.)_");
        return sb.ToString();
    }

    /// <summary>Транскрипт для промпта: «роль: текст», срез до лимита с хвоста.</summary>
    private static string FormatTranscriptForPrompt(IReadOnlyList<MeetingJournalLine>? lines)
    {
        if (lines == null || lines.Count == 0)
            return "(пустой диалог)";
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            var role = l.Role switch
            {
                "question" => "Собеседник",
                "user" => "Пользователь",
                "answer" => "Ассистент",
                _ => l.Role,
            };
            var text = (l.Text ?? "").Replace("\r", " ").Replace('\n', ' ');
            if (text.Length == 0 && l.ImageIds is { Length: > 0 })
                text = $"[{l.ImageIds.Length} изображение(й)]";
            if (text.Length == 0) continue;
            if (text.Length > 2000) text = text[..2000] + "…";
            sb.Append(role).Append(": ").Append(text).Append('\n');
            if (sb.Length > MaxTranscriptChars) break;
        }
        // Режем по лимиту; начало диалога дешевле потерять, чем хвост с решениями.
        var s = sb.ToString();
        if (s.Length > MaxTranscriptChars)
            s = "…(начало диалога опущено)…\n" + s[^MaxTranscriptChars..];
        return s;
    }

    private static string LastUserText(IReadOnlyList<MeetingJournalLine>? lines)
    {
        if (lines == null) return "";
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var l = lines[i];
            if (l.Role != "user" && l.Role != "question") continue;
            var t = (l.Text ?? "").Replace("\r", " ").Replace('\n', ' ').Trim();
            if (t.Length == 0) continue;
            return t.Length > 200 ? t[..200] + "…" : t;
        }
        return "";
    }

    private static string NewThreadTitle(MemoryMeeting source, string goal)
    {
        if (goal.Length > 0)
        {
            var firstLine = goal.Split('\n', 2)[0].Trim().TrimStart('#', ' ').Trim();
            if (firstLine.Length > 60) firstLine = firstLine[..60].TrimEnd() + "…";
            if (firstLine.Length > 0) return firstLine;
        }
        var baseTitle = (source.Title ?? "").Trim();
        return baseTitle.Length > 0 ? $"{baseTitle} — продолжение" : "Новый тред";
    }

    /// <summary>
    /// Путь для журнала нового треда: та же папка meetings/, имя = текущее время
    /// с суффиксом -2/-3 при коллизии (как в MeetingTranscriptStore). Пустая
    /// строка — когда у источника нет журнала (тред начнёт писаться лениво).
    /// </summary>
    private static string AllocateJournalPath(string sourceJournalPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(sourceJournalPath);
            if (string.IsNullOrEmpty(dir)) return "";
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var path = Path.Combine(dir, stamp + ".jsonl");
            for (var n = 2; File.Exists(path); n++)
                path = Path.Combine(dir, $"{stamp}-{n}.jsonl");
            return path;
        }
        catch { return ""; }
    }

    /// <summary>
    /// Seed-строка «answer» в журнал нового треда + sidecar meta: выжимка сразу
    /// лежит в начале контекста и видна в истории встреч. Best-effort — сбой
    /// диска не отменяет уже созданный тред.
    /// </summary>
    private static void TrySeedJournal(MemoryMeeting m, string seedText)
    {
        try
        {
            if (m.JournalPath.Length == 0) return;
            var dir = Path.GetDirectoryName(m.JournalPath);
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            var now = DateTime.Now;

            var line = JsonSerializer.Serialize(new MeetingJournalLine
            {
                Ts = now.ToString("HH:mm:ss"),
                Role = "answer",
                Text = seedText,
                Source = "main",
            });
            using (var fs = new FileStream(m.JournalPath, FileMode.Append,
                       FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
            using (var w = new StreamWriter(fs, new UTF8Encoding(true)))
                w.WriteLine(line);

            var info = new MeetingInfo
            {
                Id = Path.GetFileNameWithoutExtension(m.JournalPath),
                JournalPath = m.JournalPath,
                StartedAt = now,
                LastLineAt = now,
                LineCount = 1,
                FirstLine = seedText.Replace("\r", " ").Replace('\n', ' '),
                Title = m.Title,
            };
            var meta = Path.Combine(dir, info.Id + ".meta.json");
            var tmp = meta + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(info,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, meta, overwrite: true);
        }
        catch { /* журнал best-effort: строка появится при первой реплике */ }
    }
}
