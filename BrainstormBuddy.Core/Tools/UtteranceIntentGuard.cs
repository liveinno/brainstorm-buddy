using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Tools;

/// <summary>
/// Защита разрушительных toggle-инструментов (capture.pause/resume, mic.mute/
/// unmute, voice.stop) от двусмысленной речи: исполнитель проверяет, что в
/// реплике владельца (<see cref="BuddyToolTurnState.OwnerUtterance"/> — её
/// привязывает host-код, моделью не подделывается) есть явное намерение именно
/// на это действие. Голое «выключить» не ставит запись встречи на паузу, не
/// глушит микрофон и не гасит голосовую сессию — модель получает отказ и
/// переспрашивает. Явные просьбы («поставь встречу на паузу», «выключи
/// микрофон», «выключи омни») проходят как раньше.
///
/// Чистые предикаты без побочек — безопасны из tool-loop на любом потоке.
/// </summary>
public static partial class UtteranceIntentGuard
{
    /// <summary>Явная пауза захвата встречи: «пауза», «на паузу», «останови
    /// запись/захват», «выключи запись», «pause», «stop the recording».</summary>
    public static bool HasMeetingPauseIntent(string? utterance)
    {
        var n = Normalize(utterance);
        if (n.Length == 0) return false;
        // «пауз» намеренно подстрокой: пауза/паузу/запаузи/на паузе.
        return n.Contains("пауз", StringComparison.Ordinal)
               || RuPauseVerbObject().IsMatch(n)
               || EnPause().IsMatch(n);
    }

    /// <summary>Явное снятие паузы: «продолжи», «возобнови запись»,
    /// «сними паузу», «включи запись», «resume», «unpause».</summary>
    public static bool HasMeetingResumeIntent(string? utterance)
    {
        var n = Normalize(utterance);
        if (n.Length == 0) return false;
        return n.Contains("продолж", StringComparison.Ordinal)
               || n.Contains("возобнов", StringComparison.Ordinal)
               || RuResume().IsMatch(n)
               || EnResume().IsMatch(n);
    }

    /// <summary>Цель — микрофон: «микрофон», «мик», «microphone», «mic».
    /// Направление (mute/unmute) проверяет модель — гейт лишь отсекает реплики
    /// вообще без слова про микрофон.</summary>
    public static bool HasMicIntent(string? utterance)
    {
        var n = Normalize(utterance);
        return n.Length > 0 && MicWord().IsMatch(n);
    }

    /// <summary>Цель — голосовая сессия Omni / ассистент: «omni», «омни»,
    /// «голосовой», «voice», «ассистент», «бадди» или явные стоп-слова
    /// («стоп», «stop», «хватит», «перестань», «выключись»).</summary>
    public static bool HasVoiceStopIntent(string? utterance)
    {
        var n = Normalize(utterance);
        return n.Length > 0 && VoiceTarget().IsMatch(n);
    }

    /// <summary>Гейт исполнителя: utterance==null → вызов без проверяемой
    /// реплики (рутины/фон) — пропуск как раньше; реплика есть, но явного
    /// намерения нет → отказ (двусмысленная речь защищена).</summary>
    public static bool Denies(string? utterance, Func<string?, bool> hasIntent)
        => utterance != null && !hasIntent(utterance);

    // — Русские фразы паузы: глагол останова + объект записи/захвата/встречи —
    [GeneratedRegex(@"\b(?:останови|остановите|остановить|останавливай|останавливайте|останавливать|приостанови|приостановите|приостановить|приостанавливай|приостанавливайте|прекрати|прекратите|прекратить|прекращай|прекращайте|прекращать|прерви|прервите|прервать|прерывай|прерывайте|заверши|завершите|завершить|завершай|завершайте|выключи|выключите|выключить|выключай|выключайте|выключать|отключи|отключите|отключить|отключай|отключайте|отключать|заморозь|заморозить|замораживай|стоп)\s+(?:все\s+|всю\s+|нашу\s+|эту\s+)?(?:запис\w*|захват\w*|встреч\w*|транскри\w*|распознаван\w*|звук\w*|аудио\w*)",
        RegexOptions.CultureInvariant)]
    private static partial Regex RuPauseVerbObject();

    [GeneratedRegex(@"\bpause\b|\bpausing\b|\bhold\s+(?:the\s+)?(?:meeting|recording|capture)\b|\bstop\s+(?:the\s+)?(?:recording|capture|capturing|meeting|transcription)\b|\bhalt\s+(?:the\s+)?(?:recording|capture|meeting)\b|\bput\s+(?:the\s+)?(?:meeting|recording|capture)\s+on\s+hold\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex EnPause();

    [GeneratedRegex(@"\bсними\s+паузу|\bснять\s+паузу|\bснимай\s+паузу|\bубери\s+паузу|\bубрать\s+паузу|\bс\s+паузы|\b(?:включи|включите|включить|включай|включайте|включать|запусти|запустите|запустить|запускай|запускайте|запускать|заведи)\s+(?:запис\w*|захват\w*|встреч\w*|транскри\w*|звук\w*|аудио\w*)",
        RegexOptions.CultureInvariant)]
    private static partial Regex RuResume();

    [GeneratedRegex(@"\bresume\b|\bresuming\b|\bunpause\b|\bcontinue\s+(?:the\s+)?(?:recording|meeting|capture)\b|\bkeep\s+recording\b|\bstart\s+(?:the\s+)?(?:recording|capture)\s+again\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex EnResume();

    [GeneratedRegex(@"микрофон|микро|\bмик\b|microphone|\bmic\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex MicWord();

    [GeneratedRegex(@"omni|омни|голосов\w*|\bvoice\b|ассистент\w*|бадди|\bbuddy\b|выключись|отключись|\bстоп\b|\bstop\b|хватит|перестань",
        RegexOptions.CultureInvariant)]
    private static partial Regex VoiceTarget();

    /// <summary>Нормализация под поиск ключевых слов: trim, нижний регистр,
    /// любая пунктуация/разделитель → пробел, схлопывание пробелов (та же
    /// схема, что у VoiceSessionStopCommand).</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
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
