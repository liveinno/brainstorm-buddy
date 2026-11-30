using System.Text;
using BrainstormBuddy.Ai;

namespace BrainstormBuddy.Voice;

/// <summary>
/// Стартовый блок «свежие реплики основного чата» для системных инструкций Omni.
/// Голосовой транскрипт (<see cref="VoiceSessionTranscript"/>) содержит только
/// реплики голосовой сессии — переписка главного окна туда не попадает, и после
/// открытия/переподключения Omni отвечал «мы ведём пустой разговор в вакууме».
/// Блок компактный: последние реплики с хвоста истории в пределах бюджета,
/// каждая строка обрезана, лишние реплики сжимаются в пометку «опущено».
/// </summary>
public static class VoiceRecentChatContext
{
    /// <summary>Потолок реплик в блоке.</summary>
    public const int MaxTurns = 8;
    /// <summary>Потолок символов на одну реплику (с учётом обрезки «…»).</summary>
    public const int MaxLineChars = 300;
    /// <summary>Жёсткий потолок блока даже при щедром внешнем бюджете.</summary>
    public const int HardCapChars = 2_400;
    /// <summary>Резерв под строку-пометку «…(ещё N более ранних реплик опущено)…».</summary>
    private const int MarkerReserveChars = 48;

    private const string Header =
        "Свежие реплики ОСНОВНОГО чата Buddy (переписка пользователя с основной LLM — " +
        "это НЕ голосовой разговор; отвечай на вопросы о них уверенно, по этим строкам):";

    /// <summary>
    /// Собрать блок. Пустая история или нулевой бюджет — null (не бросает).
    /// Ошибки/пустота источника — тоже null: отсутствие блока не критично.
    /// </summary>
    public static string? Build(IReadOnlyList<ChatMessage>? turns, int budgetChars)
    {
        if (turns == null || turns.Count == 0) return null;
        var cap = Math.Min(budgetChars, HardCapChars);
        if (cap < Header.Length + 40) return null;

        // Берём свежий хвост: самые новые реплики важнее ранних. Сначала
        // набираем поместившиеся строки (резерв под пометку «опущено» заложен),
        // затем пишем заголовок + точную пометку + строки в хронологии.
        var start = Math.Max(0, turns.Count - MaxTurns);
        var remaining = cap - Header.Length - 1 - MarkerReserveChars;
        var taken = new List<string>(MaxTurns);
        var used = 0;
        for (var i = turns.Count - 1; i >= start; i--)
        {
            var line = FormatLine(turns[i]);
            if (line.Length + 1 > remaining - used) continue;
            taken.Add(line);
            used += line.Length + 1;
        }
        if (taken.Count == 0) return null;

        var dropped = turns.Count - taken.Count;
        var sb = new StringBuilder(cap);
        sb.AppendLine(Header);
        if (dropped > 0)
            sb.Append("…(ещё ").Append(dropped).AppendLine(" более ранних реплик опущено)…");
        for (var i = taken.Count - 1; i >= 0; i--)
            sb.AppendLine(taken[i]);
        return sb.ToString().TrimEnd();
    }

    private static string FormatLine(ChatMessage m)
    {
        var role = m.Role switch
        {
            var r when r.Equals("user", StringComparison.OrdinalIgnoreCase) => "user",
            var r when r.Equals("assistant", StringComparison.OrdinalIgnoreCase) => "assistant",
            var r when r.Equals("system", StringComparison.OrdinalIgnoreCase) => "system",
            var r => r,
        };
        var text = (m.Content ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        var label = $"{role}:";
        var room = MaxLineChars - label.Length - 1;
        if (room < 16) room = 16;
        if (text.Length > room) text = text[..(room - 1)].TrimEnd() + "…";
        return $"{label} {text}";
    }
}
