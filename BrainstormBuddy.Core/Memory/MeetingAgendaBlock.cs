namespace BrainstormBuddy.Memory;

/// <summary>
/// 2.58.0: построение блока &lt;meeting_agenda&gt; для системного промпта.
/// План текущей встречи (Pre-call Brief) обязан быть виден агенту с первого
/// хода — блок инъектируется безусловно (как &lt;thread_goal&gt;): даже при
/// выключенном AutoRecall, упавшем recall или отключённой памяти.
/// </summary>
public static class MeetingAgendaBlock
{
    /// <summary>XML-тег блока повестки в системном промпте.</summary>
    public const string Tag = "meeting_agenda";

    /// <summary>Короткая инструкция после блока — план учитывается с 1-го хода.</summary>
    public const string Instruction =
        "ИНСТРУКЦИЯ: выше — план текущей встречи; учитывай его с первого же сообщения.";

    /// <summary>
    /// Префикс повестки перед системным промптом. Пустая/whitespace повестка
    /// → пустая строка (блок не создаётся). Повестка обрезается по краям.
    /// </summary>
    public static string PrefixFor(string? agenda)
    {
        var text = (agenda ?? "").Trim();
        if (text.Length == 0) return "";
        return $"<{Tag}>\n{text}\n</{Tag}>\n\n{Instruction}\n\n";
    }
}
