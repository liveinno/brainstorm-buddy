namespace BrainstormBuddy.Voice;

/// <summary>Классификация реплики под останов голосовой сессии Omni.</summary>
public enum VoiceStopIntent
{
    /// <summary>Не команда останова — обычная реплика.</summary>
    None = 0,
    /// <summary>Явная формулировка останова («выключись», «стоп omni»,
    /// «stop voice mode»).</summary>
    Explicit = 1,
    /// <summary>Двусмысленная просьба «выключи(ть)» без цели: при живой
    /// сессии выключать нечего кроме самой Omni — считается стоп-командой;
    /// вне сессии реплика не должна доезжать до инструментов LLM (иначе её
    /// принимают за останов записи встречи — capture_pause).</summary>
    Ambiguous = 2,
}

/// <summary>
/// Чистый распознаватель голосовой команды «остановить сессию Omni»
/// (зеркало <see cref="VoiceModeLaunchCommand"/>). Детерминированный и
/// локальный: никакого сетевого/LLM-выхода — сессия обязана гаснуть и голова
/// закрываться, даже когда LLM не может ответить вообще.
///
/// Сопоставление строгое: вся реплика (после нормализации регистра,
/// пунктуации, пробелов и схлопывания ИДУЩИХ ПОДРЯД повторов слов —
/// «Выключись. Выключись» — естественное подчёркивание в речи) должна
/// совпасть с одной из формулировок. Отрицание («не выключайся») и вопрос
/// («почему выключился?») командой не считаются.
/// <see cref="VoiceStopIntent.Ambiguous"/> — голая просьба «выключить» без
/// цели. В контексте живой сессии выключать нечего кроме самой Omni — такая
/// реплика тоже останавливает её. Вне сессии она не должна доезжать до
/// инструментов LLM: двусмысленная речь — не повод ставить на паузу запись
/// встречи.
/// </summary>
public static class VoiceSessionStopCommand
{
    /// <summary>Финальный текст user-реплики голосовой сессии — ЯВНАЯ команда
    /// останова? <c>null</c>/пусто → false. Двусмысленные «выключи(ть)» —
    /// через <see cref="ClassifyStopIntent"/>.</summary>
    public static bool IsSessionStopCommand(string? recognizedText)
        => ClassifyStopIntent(recognizedText) == VoiceStopIntent.Explicit;

    /// <summary>Классификация финальной реплики: явная команда останова,
    /// двусмысленное «выключи(ть)» или обычная реплика (None).</summary>
    public static VoiceStopIntent ClassifyStopIntent(string? recognizedText)
    {
        var normalized = Normalize(recognizedText);
        if (normalized.Length == 0) return VoiceStopIntent.None;
        // Повтор одной и той же команды («Выключись. Выключись», «стоп, стоп»)
        // — усиление приказа, а не другая фраза: схлопываем только соседние
        // дубли слов, середину не трогаем.
        normalized = CollapseConsecutiveRepeats(normalized);
        normalized = StripAffixes(normalized);
        if (normalized.Length == 0) return VoiceStopIntent.None;
        if (StopPhrases.Contains(normalized)) return VoiceStopIntent.Explicit;
        return AmbiguousStopPhrases.Contains(normalized)
            ? VoiceStopIntent.Ambiguous
            : VoiceStopIntent.None;
    }

    /// <summary>Допустимые формулировки, приведённые <see cref="Normalize"/>.</summary>
    private static readonly HashSet<string> StopPhrases = new(StringComparer.Ordinal)
    {
        "выключись",
        "отключись",
        "выключи голосовой режим",
        "отключи голосовой режим",
        "выключи режим",
        "выключи omni",
        "выключи омни",
        "отключи omni",
        "отключи омни",
        "заверши голосовой режим",
        "завершить голосовой режим",
        "заверши omni",
        "заверши омни",
        "закрой omni",
        "закрой омни",
        "закрой голосовой режим",
        "хватит",
        "хватит слушать",
        "перестань слушать",
        "стоп",
        "стоп omni",
        "стоп омни",
        "stop",
        "stop omni",
        "stop voice mode",
        "stop listening",
        "turn off",
        "turn off voice mode",
        "shut down",
        "shut down omni",
    };

    /// <summary>Двусмысленные «выключи(ть)» без цели: объект не назван, но при
    /// живой сессии ею может быть только Omni. Глагол С объектом («выключи
    /// микрофон», «выключи свет») сюда не входит — он идёт своим инструментом.</summary>
    private static readonly HashSet<string> AmbiguousStopPhrases = new(StringComparer.Ordinal)
    {
        "выключить",
        "выключи",
        "выключи это",
        "выключи всё",
        "выключи все",
        "отключить",
        "отключи",
        "отключи это",
        "отключи всё",
        "отключи все",
        "выключи бадди",
        "отключи бадди",
        "выключи buddy",
        "отключи buddy",
        "завершить",
        "заверши",
        "закрой",
        "закрыть",
        "turn it off",
        "turn this off",
        "shut it down",
        "switch it off",
    };

    private static readonly string[] OptionalPrefixes =
    {
        "бадди ", "бади ", "buddy ", "эй ", "слушай ", "пожалуйста ",
    };

    private static readonly string[] OptionalSuffixes =
    {
        " пожалуйста", " плиз", " please",
    };

    /// <summary>«выключись выключись» → «выключись». Схлопываются только
    /// подряд идущие одинаковые слова — «не выключайся выключайся» всё равно
    /// не совпадёт ни с одной фразой после схлопа («не выключайся»).</summary>
    private static string CollapseConsecutiveRepeats(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        var start = 0;
        var prevStart = -1;
        var prevLen = 0;
        while (start <= s.Length)
        {
            var end = s.IndexOf(' ', start);
            if (end < 0) end = s.Length;
            var len = end - start;
            var same = prevStart >= 0 && prevLen == len &&
                string.CompareOrdinal(s, prevStart, s, start, len) == 0;
            if (!same)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(s, start, len);
                prevStart = start;
                prevLen = len;
            }
            start = end + 1;
        }
        return sb.ToString();
    }

    /// <summary>Снимает обращения/вежливые слова на краях фразы (итеративно),
    /// не трогая середину — то же правило, что в
    /// <see cref="VoiceModeLaunchCommand"/>.</summary>
    private static string StripAffixes(string s)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var p in OptionalPrefixes)
            {
                if (s.StartsWith(p, StringComparison.Ordinal))
                {
                    s = s[p.Length..].TrimStart();
                    changed = true;
                }
            }
            foreach (var suf in OptionalSuffixes)
            {
                if (s.EndsWith(suf, StringComparison.Ordinal))
                {
                    s = s[..^suf.Length].TrimEnd();
                    changed = true;
                }
            }
        } while (changed && s.Length > 0);
        return s;
    }

    /// <summary>Нормализация STT-текста под сравнение: trim, нижний регистр,
    /// любая пунктуация/разделитель → пробел, схлопывание пробелов.</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text.Trim())
        {
            if (char.IsLetterOrDigit(c))
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                pendingSpace = true;
            }
        }
        return sb.ToString();
    }
}
