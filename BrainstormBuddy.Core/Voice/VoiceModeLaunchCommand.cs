namespace BrainstormBuddy.Voice;

/// <summary>
/// BB-081: чистый распознаватель голосовой команды «запустить режим Omni»
/// для основного STT-контура. Никакого сетевого/LLM-выхода и никаких
/// знаний о состоянии сессии — только сравнение финального распознанного
/// текста с допустимыми формулировками.
///
/// Сопоставление строгое: вся реплика (после нормализации регистра,
/// пунктуации и пробелов) должна совпасть с одной из формулировок.
/// Реплика «не запускай omni» или вопрос «что такое omni?» командой
/// не считается. Для «Omni» принимаем и кириллическое «омни» — движки
/// STT пишут слово по-русски.
/// </summary>
public static class VoiceModeLaunchCommand
{
    /// <summary>Финальный текст основной mic-реплики — команда запуска
    /// голосового режима? <c>null</c>/пусто → false.</summary>
    public static bool IsVoiceModeLaunchCommand(string? recognizedText)
    {
        var normalized = Normalize(recognizedText);
        if (normalized.Length == 0) return false;
        normalized = StripAffixes(normalized);
        if (normalized.Length == 0) return false;
        foreach (var phrase in LaunchPhrases)
            if (normalized == phrase) return true;
        return false;
    }

    /// <summary>BB-081 §2: канальный гейт детектора запуска. Реплика допускается
    /// ТОЛЬКО с основного mic-источника при реально слушающем микрофоне:
    /// <paramref name="captureMic"/>==false (MicAudioBuffer/capture не созданы),
    /// <paramref name="micMuted"/> (фреймы выбрасываются до буфера) или
    /// <paramref name="audioPaused"/> (AudioEngine остановлен) означают, что
    /// фонового прослушивания нет, а mic-текст в очереди — тест-инъекция
    /// (BUDDY_SPEECH_INJECT_FILE) или хвост буфера, снятый до срабатывания
    /// выключателя: командой он не считается и идёт обычным путём.
    /// Чистый предикат без побочек — безопасен из воркера STT.</summary>
    public static bool CanAcceptFromMainStt(string? source, bool captureMic, bool micMuted, bool audioPaused)
        => string.Equals(source, "mic", StringComparison.Ordinal)
           && captureMic && !micMuted && !audioPaused;

    /// <summary>Канальный гейт досылки реплики основного STT-контура в живую
    /// голосовую сессию (зеркало журнала → PushExternalTurnContextAsync):
    /// реплика собственного mic-канала при стоящем «мик выкл» сессии НЕ уходит —
    /// иначе заглушённая речь доезжала бы до Omni текстом (SendTextContextAsync),
    /// хотя её аудио-кадры send-path уже отсекает. Loopback и наборанные в чат
    /// реплики mute не закрывает: собеседника и текст Omni слышать должен.
    /// Чистый предикат без побочек — безопасен из воркера STT.</summary>
    public static bool CanFeedMainSttTurnToVoiceSession(string? sttChannel, bool sessionMicMuted)
        => !(string.Equals(sttChannel, "mic", StringComparison.Ordinal) && sessionMicMuted);

    /// <summary>Допустимые формулировки, приведённые <see cref="Normalize"/>.</summary>
    private static readonly string[] LaunchPhrases =
    {
        // Матрица {открой|включи|запусти} × {голосовой режим|omni|омни|режим omni|режим омни}:
        // строгий whole-phrase match после снятия вежливых обращений, риска
        // ложных срабатываний на отрицаниях («не запускай…») или вопросах нет.
        "открой голосовой режим",
        "включи голосовой режим",
        "запусти голосовой режим",
        "перейди в голосовой режим",
        "давай поговорим голосом",
        "открой omni",
        "открой омни",
        "включи omni",
        "включи омни",
        "запусти omni",
        "запусти омни",
        "открой режим omni",
        "открой режим омни",
        "включи режим omni",
        "включи режим омни",
        "запусти режим omni",
        "запусти режим омни",
    };

    private static readonly string[] OptionalPrefixes =
    {
        "бадди ", "бади ", "buddy ", "эй ", "привет ", "слушай ", "пожалуйста ",
    };

    private static readonly string[] OptionalSuffixes =
    {
        " пожалуйста", " плиз", " please",
    };

    /// <summary>Снимает обращения/вежливые слова на краях фразы (итеративно),
    /// не трогая середину — отрицание «бадди не открывай…» останется с «не» и
    /// будет отвергнуто.</summary>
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
