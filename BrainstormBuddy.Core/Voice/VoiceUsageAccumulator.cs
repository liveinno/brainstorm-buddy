using System.Threading;

namespace BrainstormBuddy.Voice;

/// <summary>Снимок расхода голосового режима за ТЕКУЩИЙ разговор Omni.</summary>
/// <param name="InputTextTokens">Входные текстовые токены (без кэша).</param>
/// <param name="InputCachedTextTokens">Входные текстовые токены, прочитанные из кэша провайдера.</param>
/// <param name="InputAudioTokens">Входные аудиотокены.</param>
/// <param name="OutputTextTokens">Выходные текстовые токены.</param>
/// <param name="OutputAudioTokens">Выходные аудиотокены.</param>
/// <param name="SessionSeconds">Биллинговые секунды сессии (поминутный тариф).</param>
public readonly record struct VoiceUsageTotals(
    int InputTextTokens,
    int InputCachedTextTokens,
    int InputAudioTokens,
    int OutputTextTokens,
    int OutputAudioTokens,
    double SessionSeconds)
{
    /// <summary>Суммарные биллинговые токены. Кэшированный вход — ПОДМНОЖЕСТВО
    /// InputTextTokens (OpenAI: input_token_details.cached_tokens входит в
    /// text_tokens), поэтому прибавляется только неучтённый хвост — иначе
    /// счётчик задваивал кэш-часть на каждом ответе.</summary>
    public int TotalTokens =>
        InputTextTokens + Math.Max(0, InputCachedTextTokens - InputTextTokens)
        + InputAudioTokens + OutputTextTokens + OutputAudioTokens;
}

/// <summary>
/// Потокобезопасный накопитель usage за текущий разговор Omni. Сбрасывается
/// вместе с разговорным контекстом («Новый чат»/очистка истории —
/// <see cref="VoiceSessionController.ClearConversationContext"/>), а НЕ на
/// reconnect: разрыв сокета тот же разговор, счётчик продолжает копить.
/// Принимает ДЕЛЬТА-репорты транспортов (см. VoiceUsageReport).
/// </summary>
public sealed class VoiceUsageAccumulator
{
    private int _inputText;
    private int _inputCached;
    private int _inputAudio;
    private int _outputText;
    private int _outputAudio;
    private long _sessionMillis;

    /// <summary>Добавить дельта-репорт. Нулевые и отрицательные поля игнорируются.</summary>
    public void Add(VoiceUsageReport? report)
    {
        if (report == null) return;
        if (report.InputTextTokens > 0) Interlocked.Add(ref _inputText, report.InputTextTokens);
        if (report.InputCachedTextTokens > 0) Interlocked.Add(ref _inputCached, report.InputCachedTextTokens);
        if (report.InputAudioTokens > 0) Interlocked.Add(ref _inputAudio, report.InputAudioTokens);
        if (report.OutputTextTokens > 0) Interlocked.Add(ref _outputText, report.OutputTextTokens);
        if (report.OutputAudioTokens > 0) Interlocked.Add(ref _outputAudio, report.OutputAudioTokens);
        if (report.SessionSeconds > 0)
        {
            var ms = (long)Math.Round(report.SessionSeconds * 1000.0);
            if (ms > 0) Interlocked.Add(ref _sessionMillis, ms);
        }
    }

    /// <summary>Обнулить счётчики («Новый чат»).</summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _inputText, 0);
        Interlocked.Exchange(ref _inputCached, 0);
        Interlocked.Exchange(ref _inputAudio, 0);
        Interlocked.Exchange(ref _outputText, 0);
        Interlocked.Exchange(ref _outputAudio, 0);
        Interlocked.Exchange(ref _sessionMillis, 0);
    }

    /// <summary>Текущий снимок накопленного расхода.</summary>
    public VoiceUsageTotals Snapshot() => new(
        Volatile.Read(ref _inputText),
        Volatile.Read(ref _inputCached),
        Volatile.Read(ref _inputAudio),
        Volatile.Read(ref _outputText),
        Volatile.Read(ref _outputAudio),
        Volatile.Read(ref _sessionMillis) / 1000.0);
}
