using BrainstormBuddy.Tools;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using BrainstormBuddy.Services;
using BrainstormBuddy.Voice.Local;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>
/// Превращает полный текстовый ответ основной LLM в короткий «разговорный бриф»
/// для голосового канала: вырезает код-фенсы, таблицы, заголовки, маркеры списков,
/// цитаты, сырые URL, HTML-теги и markdown-акценты, схлопывает пробелы и
/// ограничивает результат ~300 символами. Для режима
/// <see cref="VoiceDelegationOutputMode.ChatArtifactOnly"/> голосовая часть
/// намеренно пустая — полный ответ уходит только в ленту чата.
/// </summary>
public static partial class VoiceSpeechSanitizer
{
    /// <summary>Верхняя граница разговорного брифа (Omni не зачитывает простыни).</summary>
    public const int MaxSpokenBriefChars = 300;

    private static readonly Regex s_url = new(
        @"https?://\S+|www\.\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_inlineCode = new(
        @"`([^`]*)`",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_image = new(
        @"!\[[^\]]*\]\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_link = new(
        @"\[([^\]]*)\]\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_heading = new(
        @"^\s{0,3}#{1,6}\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_quote = new(
        @"^\s{0,3}>{1,2}\s?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_bullet = new(
        @"^\s*(?:[-*+]|\d{1,3}[.)])\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Разделители markdown-таблиц и горизонтальные линии: ---, |---|, :---:, ***.
    private static readonly Regex s_ruleOrTableDivider = new(
        @"^[\s\-*:_|]{3,}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_htmlTag = new(
        @"</?[a-zA-Z][^>]*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_emphasis = new(
        @"\*{1,3}([^*\n]+)\*{1,3}|_{1,3}([^_\n]+)_{1,3}|~~([^~\n]+)~~",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_multiSpace = new(
        @"\s{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Собирает разговорный бриф. Если <paramref name="existingBrief"/> непуст —
    /// он уже готов каналом ответа, возвращаем его после зачистки. Иначе бриф
    /// вырезается из <paramref name="fullAnswer"/>. Результат всегда уложен
    /// в <see cref="MaxSpokenBriefChars"/>; обрезанный текст заканчивается «…».
    /// </summary>
    public static string ToSpokenBrief(
        string? fullAnswer,
        string? existingBrief,
        VoiceDelegationOutputMode outputMode)
    {
        if (outputMode == VoiceDelegationOutputMode.ChatArtifactOnly)
            return string.Empty;

        var source = !string.IsNullOrWhiteSpace(existingBrief) ? existingBrief : fullAnswer;
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        // BB-081: бриф озвучивается голосовой моделью — вычищаем протечки
        // <think>/CoT-преамбулы и служебную саморефлексию из ответа основной
        // LLM до markdown-зачистки, иначе голос прочитает рассуждения вслух.
        source = BrainstormBuddy.Ai.LlmAnswerSanitizer.Sanitize(source) ?? source;
        var brief = VoiceReplyGuard.ScrubStatic(StripMarkdown(source));
        if (string.IsNullOrEmpty(brief))
            return string.Empty;
        if (brief.Length <= MaxSpokenBriefChars)
            return brief;

        // Резервируем место под «…», чтобы итог строго не превышал лимит.
        var cut = brief[..(MaxSpokenBriefChars - 1)].TrimEnd();
        var lastSpace = cut.LastIndexOf(' ');
        // Не рвём слово посередине, если обрезка пришлась на его середину.
        if (lastSpace > MaxSpokenBriefChars / 2)
            cut = cut[..lastSpace];
        return cut.TrimEnd(' ', '.', ',', ';', ':') + "…";
    }

    private static string StripMarkdown(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inFence = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence)
                continue;

            // Строки таблиц и горизонтальные линии в голосе не читаем.
            if (trimmed[0] == '|' || s_ruleOrTableDivider.IsMatch(trimmed))
                continue;

            line = s_heading.Replace(line, string.Empty);
            line = s_quote.Replace(line, string.Empty);
            line = s_bullet.Replace(line, string.Empty);
            line = s_image.Replace(line, string.Empty);
            line = s_link.Replace(line, "$1");
            line = s_url.Replace(line, string.Empty);
            line = s_inlineCode.Replace(line, "$1");
            line = s_htmlTag.Replace(line, string.Empty);
            line = s_emphasis.Replace(line, m => m.Groups[1].Success ? m.Groups[1].Value
                                                       : m.Groups[2].Success ? m.Groups[2].Value
                                                       : m.Groups[3].Value);

            var cleaned = s_multiSpace.Replace(line, " ").Trim();
            if (cleaned.Length == 0)
                continue;

            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(cleaned);
        }

        return sb.ToString();
    }
}

/// <summary>
/// Мост между голосовым Omni и основной LLM главного окна (TZ §4.3).
/// <see cref="EnqueueDelegation"/> НЕ блокирует вызывающего (&lt; 2 мс): задача
/// уходит в <see cref="IVoiceMainLlmHost.ExecuteDelegatedTaskAsync"/> на фоновом
/// потоке, а вызывающий сразу получает <c>jobId</c> для мгновенного ack.
/// По завершении — ровно один раз — обновлённое завершение (с зачищенным
/// разговорным брифом) уходит в <c>onCompletedAsync</c> и в событие
/// <see cref="JobCompleted"/>; <see cref="ActiveJobCount"/> декрементируется
/// ДО этих колбэков, чтобы слушатели видели актуальный остаток фоновой работы.
/// </summary>
public sealed class VoiceBrainBridge : IVoiceBrainBridge, IDisposable
{
    private sealed record JobEntry(CancellationTokenSource Cts, VoiceDelegatedJobInfo Info);

    private readonly IVoiceMainLlmHost _host;
    private readonly LoggingService? _logger;
    private readonly ConcurrentDictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);
    private int _activeJobCount;
    private int _jobSeq;
    private int _disposed;

    public VoiceBrainBridge(IVoiceMainLlmHost host, LoggingService? logger = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _logger = logger;
    }

    /// <inheritdoc />
    public int ActiveJobCount => Volatile.Read(ref _activeJobCount);

    /// <inheritdoc />
    public IReadOnlyList<VoiceDelegatedJobInfo> ActiveJobs
        => _jobs.Values.Select(j => j.Info).ToList();

    /// <inheritdoc />
    public event Action<int>? ActiveJobCountChanged;

    /// <inheritdoc />
    public event Action<VoiceDelegationCompleted>? JobCompleted;

    /// <inheritdoc />
    public string EnqueueDelegation(
        string taskPrompt,
        VoiceDelegationScope scope,
        VoiceDelegationOutputMode outputMode,
        string? meetingKey,
        Func<VoiceDelegationCompleted, Task>? onCompletedAsync = null,
        string? originCallId = null,
        BuddyToolScope? toolScope = null,
        BuddyToolTurnState? turnState = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(VoiceBrainBridge));
        if (string.IsNullOrWhiteSpace(taskPrompt))
            throw new ArgumentException("Delegated task prompt must be non-empty.", nameof(taskPrompt));

        var seq = Interlocked.Increment(ref _jobSeq);
        var jobId = $"vjob-{seq}-{Guid.NewGuid():N}"[..17]; // 5+4+8: компактно, уникально в рамках сессии
        var cts = new CancellationTokenSource();
        var preview = taskPrompt.Trim();
        if (preview.Length > 140) preview = preview[..139].TrimEnd() + "…";
        _jobs[jobId] = new JobEntry(cts, new VoiceDelegatedJobInfo(
            jobId, preview, scope, outputMode, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        var count = Interlocked.Increment(ref _activeJobCount);
        RaiseCountChanged(count);
        _logger?.Info($"Voice delegation {jobId} queued (scope={scope}, mode={outputMode}, active={count}).", "VoiceBridge");

        // BB-079: origin/scope едут структурными полями запроса — host строит
        // из них BuddyToolContext{Actor=Delegation,ParentActor=Voice} и
        // intersection-scope для дочерних tool-вызовов (никакого разбора текста).
        var request = new VoiceDelegationRequest(
            jobId, taskPrompt, scope, outputMode, meetingKey, originCallId, toolScope, turnState);
        _ = Task.Run(() => RunJobAsync(request, cts, onCompletedAsync), CancellationToken.None);
        return jobId;
    }
    /// <inheritdoc />
    public VoiceMeetingSnapshot PeekMeetingState(int maxRecentTurns = 8)
        => _host.GetMeetingSnapshot(Math.Clamp(maxRecentTurns, 1, 20));

    /// <inheritdoc />
    public bool CancelJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return false;
        if (!_jobs.TryGetValue(jobId, out var entry)) return false;
        try { entry.Cts.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        _logger?.Info($"Voice delegation {jobId} cancel requested", "VoiceBridge");
        return true;
    }

    /// <summary>
    /// Отменяет все летящие делегирования (завершение голосовой сессии / выход
    /// приложения). Неблокирующий: джобы сами доведут завершение с
    /// <c>Success=false</c> и корректно уменьшат счётчик.
    /// </summary>
    public void CancelAll()
    {
        foreach (var entry in _jobs.Values)
        {
            try { entry.Cts.Cancel(); }
            catch (ObjectDisposedException) { /* гонка с finally-диспозом токена */ }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        CancelAll();
    }

    private async Task RunJobAsync(
        VoiceDelegationRequest request,
        CancellationTokenSource cts,
        Func<VoiceDelegationCompleted, Task>? onCompletedAsync)
    {
        VoiceDelegationCompleted completed;
        try
        {
            var raw = await _host.ExecuteDelegatedTaskAsync(request, cts.Token).ConfigureAwait(false);

            // Канал мог вернуть сырым markdown-ответ: гарантируем spoken-формат
            // и лимит длины независимо от реализации хоста.
            var brief = VoiceSpeechSanitizer.ToSpokenBrief(
                raw.FullAnswer, raw.VoiceBrief, request.OutputMode);
            completed = raw with { VoiceBrief = brief, OutputMode = request.OutputMode };
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            completed = new VoiceDelegationCompleted(
                request.JobId, request.TaskPrompt,
                FullAnswer: string.Empty,
                VoiceBrief: string.Empty,
                OutputMode: request.OutputMode,
                Success: false,
                Error: "cancelled");
        }
        catch (Exception ex)
        {
            _logger?.Error($"Voice delegation {request.JobId} failed", ex, "VoiceBridge");
            completed = new VoiceDelegationCompleted(
                request.JobId, request.TaskPrompt,
                FullAnswer: string.Empty,
                VoiceBrief: string.Empty,
                OutputMode: request.OutputMode,
                Success: false,
                Error: ex.Message);
        }
        finally
        {
            _jobs.TryRemove(request.JobId, out _);
            cts.Dispose();
        }

        // Декремент и уведомление счётчика — ДО колбэков завершения:
        // слушатели (в т.ч. delegate_to_main_llm → SetBackgroundWorkActive)
        // должны видеть остаток без только что завершившейся джобы.
        var remaining = Interlocked.Decrement(ref _activeJobCount);
        RaiseCountChanged(remaining);

        // Ровно одна точка доставки результата: колбэк вызова и событие.
        if (onCompletedAsync is not null)
        {
            try { await onCompletedAsync(completed).ConfigureAwait(false); }
            catch (Exception ex) { _logger?.Error($"Voice delegation {request.JobId} completion callback failed", ex, "VoiceBridge"); }
        }

        var handler = JobCompleted;
        if (handler is not null)
        {
            try { handler(completed); }
            catch (Exception ex) { _logger?.Error($"Voice delegation {request.JobId} event handler failed", ex, "VoiceBridge"); }
        }
    }

    private void RaiseCountChanged(int value)
    {
        var handler = ActiveJobCountChanged;
        if (handler is null)
            return;
        try { handler(value); }
        catch (Exception ex) { _logger?.Error("ActiveJobCountChanged handler failed", ex, "VoiceBridge"); }
    }
}
