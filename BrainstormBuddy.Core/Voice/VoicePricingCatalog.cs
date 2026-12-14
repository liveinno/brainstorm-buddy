using System.Globalization;

namespace BrainstormBuddy.Voice;

/// <summary>Тариф одной realtime/live-модели.</summary>
/// <param name="CanonicalId">Канонический (provider-prefixed) ID модели.</param>
/// <param name="TextInputPer1M">USD за 1M входных текстовых токенов; null — модель не на потокенном тарифе.</param>
/// <param name="CachedInputPer1M">USD за 1M входных токенов из кэша; null = не дифференцирован (идёт по TextInputPer1M).</param>
/// <param name="AudioInputPer1M">USD за 1M входных аудиотокенов.</param>
/// <param name="TextOutputPer1M">USD за 1M выходных текстовых токенов.</param>
/// <param name="AudioOutputPer1M">USD за 1M выходных аудиотокенов.</param>
/// <param name="PerMinuteUsd">USD за минуту сессии (поминутная тарификация без токенов); null — потокенная модель.</param>
/// <param name="Aliases">Допустимые формы ID (без префикса провайдера, старые имена).</param>
public sealed record VoiceModelPricing(
    string CanonicalId,
    double? TextInputPer1M,
    double? CachedInputPer1M,
    double? AudioInputPer1M,
    double? TextOutputPer1M,
    double? AudioOutputPer1M,
    double? PerMinuteUsd,
    string[] Aliases);

/// <summary>
/// Прайс голосовых realtime/live-моделей AIMLAPI.
/// Ставки выведены из ФАКТИЧЕСКОГО биллинга владельца (app.aimlapi.com → Logs,
/// регрессия cost = rates × токены по 388 записям 2026-10-28..2026-11-26,
/// сырой дамп .work/bb090-cost/logs-raw.json, сводка prices.md):
/// максимальная погрешность записи &lt; 0.001 цента — совпадает с
/// документированными тарифами провайдеров (OpenAI: rt-2.1 $4/$32/$24/$64,
/// Google Live API: $0.75/$3/$4.5/$12).
/// Поминутные модели (Grok Voice $0.08/мин по xAI, GPT-Live $0.05/мин)
/// биллятся секундами сессии — токены в ответе gateway не отдают.
/// gpt-realtime-2.1-mini: входные $0.8 текст / $5 аудио, выход $2.4 текст /
/// $20 аудио; кэшированный вход в логах не различается от свежего —
/// тарифицируется по TextInputPer1M (погрешность счётчика &lt; цента на чат).
/// </summary>
public static class VoicePricingCatalog
{
    private static readonly VoiceModelPricing[] s_rates =
    {
        new("openai/gpt-realtime-2.1",
            TextInputPer1M: 4.0, CachedInputPer1M: 0.4, AudioInputPer1M: 32.0,
            TextOutputPer1M: 24.0, AudioOutputPer1M: 64.0, PerMinuteUsd: null,
            Aliases: new[] { "gpt-realtime-2.1", "openai/gpt-realtime", "gpt-realtime" }),
        new("openai/gpt-realtime-2.1-mini",
            TextInputPer1M: 0.8, CachedInputPer1M: null, AudioInputPer1M: 5.0,
            TextOutputPer1M: 2.4, AudioOutputPer1M: 20.0, PerMinuteUsd: null,
            Aliases: new[] { "gpt-realtime-2.1-mini", "openai/gpt-realtime-mini", "gpt-realtime-mini" }),
        new("google/gemini-3.8-live",
            TextInputPer1M: 0.75, CachedInputPer1M: null, AudioInputPer1M: 3.0,
            TextOutputPer1M: 4.5, AudioOutputPer1M: 12.0, PerMinuteUsd: null,
            Aliases: new[] { "gemini-3.8-live", "models/gemini-3.8-live", "models/google/gemini-3.8-live" }),
        new("x-ai/grok-voice-think-fast-2.0",
            TextInputPer1M: null, CachedInputPer1M: null, AudioInputPer1M: null,
            TextOutputPer1M: null, AudioOutputPer1M: null, PerMinuteUsd: 0.08,
            Aliases: new[] { "grok-voice-think-fast-2.0", "x-ai/grok-voice-latest", "grok-voice-latest" }),
        new("openai/gpt-live-1",
            TextInputPer1M: null, CachedInputPer1M: null, AudioInputPer1M: null,
            TextOutputPer1M: null, AudioOutputPer1M: null, PerMinuteUsd: 0.05,
            Aliases: new[] { "gpt-live-1", "gpt-live" }),
    };

    private static readonly Dictionary<string, VoiceModelPricing> s_byId = BuildLookup();

    /// <summary>Найти тариф по ID модели в любой документированной форме. null — модель неизвестна.</summary>
    public static VoiceModelPricing? Find(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        return s_byId.TryGetValue(modelId.Trim(), out var p) ? p : null;
    }

    /// <summary>
    /// Стоимость накопленного usage, USD. null — тариф модели неизвестен
    /// (показываем только токены, $ не выдумываем).
    /// </summary>
    public static double? ComputeCostUsd(VoiceUsageTotals totals, string? modelId)
    {
        var p = Find(modelId);
        if (p == null) return null;

        if (p.PerMinuteUsd.HasValue)
            return totals.SessionSeconds / 60.0 * p.PerMinuteUsd.Value;

        var cachedRate = p.CachedInputPer1M ?? p.TextInputPer1M ?? 0;
        // cached входит в состав InputTextTokens (input_token_details.cached_tokens
        // — подмножество text_tokens): дифтариф применяем к кэш-части, а остаток
        // входа — к свежим текстовым токенам. Хвост сверх входа (шлюз отдал
        // кэш отдельной строкой) идёт по кэш-ставке, но без задвоения.
        var cachedBilled = Math.Min(totals.InputCachedTextTokens, totals.InputTextTokens);
        var cachedExtra = Math.Max(0, totals.InputCachedTextTokens - totals.InputTextTokens);
        var freshText = totals.InputTextTokens - cachedBilled;
        var usd =
            freshText * (p.TextInputPer1M ?? 0) +
            (cachedBilled + cachedExtra) * cachedRate +
            totals.InputAudioTokens * (p.AudioInputPer1M ?? 0) +
            totals.OutputTextTokens * (p.TextOutputPer1M ?? 0) +
            totals.OutputAudioTokens * (p.AudioOutputPer1M ?? 0);
        return usd / 1_000_000.0;
    }

    /// <summary>Компактный формат счётчика токенов: "12.4K" / "986" / "1.2M" (инвариантный).</summary>
    public static string FormatTokens(int tokens)
    {
        if (tokens >= 1_000_000) return (tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        if (tokens >= 1_000) return (tokens / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K";
        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, VoiceModelPricing> BuildLookup()
    {
        var map = new Dictionary<string, VoiceModelPricing>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in s_rates)
        {
            map[p.CanonicalId] = p;
            foreach (var a in p.Aliases)
                map[a] = p;
        }
        return map;
    }
}
