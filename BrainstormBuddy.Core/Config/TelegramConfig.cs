using System.Text.Json.Serialization;

namespace BrainstormBuddy.Config;

/// <summary>
/// Интеграция Telegram-бота (Bot API long-polling): удалённое управление Buddy,
/// запросы к основному LLM-агенту (текст/фото/файлы/голосовые), пересланные
/// голосовые через встроенный STT с сохранением контекста, скриншоты экрана.
/// Доступ строго по белому списку AdminUserIds (Telegram numeric user_id).
/// </summary>
public sealed class TelegramConfig
{
    /// <summary>Включить Telegram-бота (подключается при старте приложения или сохранении настроек).</summary>
    [JsonPropertyName("Enabled")]
    public bool Enabled { get; set; } = false;

    /// <summary>Токен бота от @BotFather (вида 123456:ABC...).</summary>
    [JsonPropertyName("BotToken")]
    public string BotToken { get; set; } = "";

    /// <summary>
    /// Белый список числовых Telegram user_id администраторов (через запятую/пробел,
    /// например "123456789"). Пустой список = бот никого не пускает (безопасный дефолт).
    /// </summary>
    [JsonPropertyName("AdminUserIds")]
    public string AdminUserIds { get; set; } = "";

    /// <summary>Автоматически запускать polling при старте Buddy (когда Enabled=true).</summary>
    [JsonPropertyName("AutoStart")]
    public bool AutoStart { get; set; } = true;

    /// <summary>
    /// Движок встроенной транскрибации голосовых/аудио из Telegram:
    /// "meeting" (текущий движок звонка — дефолт, без железных оверрайдов файлового
    /// окна) | "gigaam" | "whisper" | "cloud". Явно заданный движок сохраняется.
    /// </summary>
    [JsonPropertyName("VoiceSttEngine")]
    public string VoiceSttEngine { get; set; } = "meeting";

    /// <summary>Автоматически предлагать помощь/анализ по пересланным чужим голосовым (не только транскрипт).</summary>
    [JsonPropertyName("AssistForwardedVoice")]
    public bool AssistForwardedVoice { get; set; } = true;

    /// <summary>Дублировать сообщения и ответы из Telegram в главный чат Buddy (общий контекст).</summary>
    [JsonPropertyName("SyncWithMainChat")]
    public bool SyncWithMainChat { get; set; } = true;

    /// <summary>Таймаут getUpdates long-polling в секундах (5..50).</summary>
    [JsonPropertyName("PollTimeoutSeconds")]
    public int PollTimeoutSeconds { get; set; } = 25;

    /// <summary>
    /// Режим форматирования исходящих сообщений Telegram: "Rich" (по умолчанию —
    /// sendRichMessage, серверный рендер markdown, Bot API 10.4) | "HTML" | "MarkdownV2"
    /// | "Plain" | "Widget". Пустое/нераспознанное (legacy) значение при загрузке
    /// мигрируется в "Rich"; явно выбранные режимы сохраняются как есть.
    /// </summary>
    [JsonPropertyName("ParseMode")]
    public string ParseMode
    {
        get => _parseMode;
        set => _parseMode = NormalizeParseModeSetting(value);
    }

    private string _parseMode = "Rich";

    /// <summary>Нормализация сохранённого режима: пусто/legacy/мусор → "Rich", валидные режимы → канон.</summary>
    internal static string NormalizeParseModeSetting(string? value)
    {
        if (Telegram.TelegramMarkdownFormatter.TryNormalizeParseModeArg(value,
                out var normalized, out _) && normalized is not null)
            return normalized;
        return "Rich";
    }

    /// <summary>Разрешить Buddy (Main LLM / Omni) отправлять фото/аудио/видео/документы и сообщения в чат администратора через инструменты telegram_*.</summary>
    [JsonPropertyName("AllowMediaSend")]
    public bool AllowMediaSend { get; set; } = true;

    /// <summary>Парсит AdminUserIds в множество валидных положительных Telegram ID.</summary>
    public HashSet<long> ParseAdminIds()
    {
        var set = new HashSet<long>();
        if (string.IsNullOrWhiteSpace(AdminUserIds)) return set;
        foreach (var part in AdminUserIds.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(part.Trim(), out var id) && id > 0)
                set.Add(id);
        }
        return set;
    }
}
