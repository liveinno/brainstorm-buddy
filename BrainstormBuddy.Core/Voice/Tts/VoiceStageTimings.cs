using System.Globalization;
using System.Text;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Тайминги стадий голосового/текстового оборота (секунды) для компактной
/// пилюли в главном окне и статусной строке голосового окна.
/// Чистые функции — рендер и выбор «узкого места» отделены от WPF и тестируемы.
/// </summary>
public static class VoiceStageTimings
{
    /// <summary>Стадия-«узкое место» выше этого порога — тёплый warn-цвет.</summary>
    public const double WarnThresholdSec = 2.5;
    /// <summary>Стадия-«узкое место» выше этого порога — критический цвет.</summary>
    public const double ErrorThresholdSec = 6.0;

    /// <summary>Три уровня подсветки узкого места.</summary>
    public enum Severity { Normal, Warn, Error }

    /// <summary>Идентификаторы стадий.</summary>
    public enum Stage { Stt, Llm, Tts }

    /// <summary>
    /// Компактная строка «STT 0.3с · LLM 1.8с · TTS 2.4с · Σ 4.5с».
    /// Пустые стадии пропускаются; без единого измерения — пустая строка.
    /// </summary>
    public static string Format(double? sttSec, double? llmSec, double? ttsSec)
    {
        var sb = new StringBuilder(48);
        Append(sb, "STT", sttSec);
        Append(sb, "LLM", llmSec);
        Append(sb, "TTS", ttsSec);
        var total = (sttSec ?? 0) + (llmSec ?? 0) + (ttsSec ?? 0);
        if (sb.Length > 0)
            sb.Append(" · Σ ").Append(Sec(total));
        return sb.ToString();
    }

    /// <summary>Подробный тултип: каждая измеренная стадия в мс + сумма.</summary>
    public static string Tooltip(double? sttSec, double? llmSec, double? ttsSec, string? sourceLabel = null)
    {
        var parts = new List<string>(4);
        if (sttSec is { } s) parts.Add($"STT (распознавание речи): {s * 1000:F0} мс");
        if (llmSec is { } l) parts.Add($"LLM (ответ модели): {l * 1000:F0} мс");
        if (ttsSec is { } t) parts.Add($"TTS (синтез речи): {t * 1000:F0} мс");
        if (parts.Count == 0) return "";
        var total = (sttSec ?? 0) + (llmSec ?? 0) + (ttsSec ?? 0);
        var head = string.IsNullOrWhiteSpace(sourceLabel) ? "Тайминги оборота" : $"Тайминги оборота ({sourceLabel})";
        return $"{head}\n{string.Join("\n", parts)}\nΣ итого: {total * 1000:F0} мс";
    }

    /// <summary>Самая медленная измеренная стадия (null — измерений нет).</summary>
    public static Stage? Bottleneck(double? sttSec, double? llmSec, double? ttsSec)
    {
        Stage? best = null;
        double max = -1;
        void Scan(Stage st, double? v)
        {
            if (v is { } sec && sec > max) { max = sec; best = st; }
        }
        Scan(Stage.Stt, sttSec); Scan(Stage.Llm, llmSec); Scan(Stage.Tts, ttsSec);
        return best;
    }

    /// <summary>Подсветка самой медленной стадии: &gt;6с — Error, &gt;2.5с — Warn.</summary>
    public static Severity SeverityOf(double? sttSec, double? llmSec, double? ttsSec)
    {
        var max = Math.Max(sttSec ?? 0, Math.Max(llmSec ?? 0, ttsSec ?? 0));
        if (max > ErrorThresholdSec) return Severity.Error;
        if (max > WarnThresholdSec) return Severity.Warn;
        return Severity.Normal;
    }

    private static void Append(StringBuilder sb, string name, double? v)
    {
        if (v is not { } sec) return;
        if (sb.Length > 0) sb.Append(" · ");
        sb.Append(name).Append(' ').Append(Sec(sec));
    }

    private static string Sec(double v) =>
        v.ToString("F1", CultureInfo.InvariantCulture) + "с";
}
