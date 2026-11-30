using System.Text;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Core.Import;

/// <summary>
/// Экстрактор диалогов из открытых вкладок браузера через Browser Relay
/// (BB-085): Qwen, DeepSeek, Perplexity, Gemini, ChatGPT Web, Claude Web.
/// Работает только фиксированными командами протокола релея
/// (tabs / snapshot / act scroll) — JS-eval наружу не уходит.
/// Чтение длинных тредов — постраничное: snapshot → скролл вверх → snapshot,
/// пока текст не перестанет меняться. Пауза через <see cref="Pause"/>/
/// <see cref="Resume"/> (WaitHandle), остановка — CancellationToken.
/// </summary>
public sealed class BrowserConversationExtractor
{
    /// <summary>Известные провайдеры веб-чатов: host-фрагмент → (id, имя).
    /// Порядок важен — первый подошедший host побеждает.</summary>
    public static readonly IReadOnlyList<(string HostFragment, string ProviderId, string Label)>
        KnownProviders = new (string, string, string)[]
        {
            ("chat.qwen", "qwen", "Qwen"),
            ("qwen.ai", "qwen", "Qwen"),
            ("chat.deepseek", "deepseek", "DeepSeek"),
            ("perplexity.ai", "perplexity", "Perplexity"),
            ("gemini.google", "gemini", "Gemini"),
            ("chatgpt.com", "chatgpt-web", "ChatGPT"),
            ("chat.openai.com", "chatgpt-web", "ChatGPT"),
            ("claude.ai", "claude-web", "Claude"),
            ("copilot.microsoft.com", "copilot", "Copilot"),
            ("grok.com", "grok", "Grok"),
            ("chat.mistral.ai", "mistral", "Mistral"),
        };

    /// <summary>Определить известного провайдера по URL вкладки.</summary>
    public static (string ProviderId, string Label)? MatchProvider(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        string host;
        try { host = new Uri(url).Host; }
        catch { return null; }
        foreach (var p in KnownProviders)
        {
            if (host.Contains(p.HostFragment, StringComparison.OrdinalIgnoreCase))
                return (p.ProviderId, p.Label);
        }
        return null;
    }

    /// <summary>Макс. страниц (snapshot↔scroll) на одну вкладку — предохранитель
    /// от бесконечной ленивой подгрузки.</summary>
    public int MaxPages { get; set; } = 24;
    /// <summary>Пауза между скроллом и snapshot (ленивая подгрузка DOM).</summary>
    public TimeSpan PageDelay { get; set; } = TimeSpan.FromMilliseconds(450);
    /// <summary>Марка неподдерживаемой страницы: текст вкладки короче порога
    /// либо вкладка вообще не читается.</summary>
    public int MinTextChars { get; set; } = 40;

    /// <summary>
    /// Тестовый хук: парсер плоского текста snapshot → реплики. По умолчанию —
    /// эвристика <see cref="ParseSnapshotText"/> (чередование блоков,
    /// маркеры «You/Вы/Assistant»). Инжектится в тестах для проверки оркестрации.
    /// </summary>
    public Func<string, string?, List<ImportedMessage>>? TextParser { get; set; }

    private readonly IBrowserRelayClient _relay;
    private volatile bool _paused;

    public BrowserConversationExtractor(IBrowserRelayClient relay)
        => _relay = relay ?? throw new ArgumentNullException(nameof(relay));

    /// <summary>Поставить чтение на паузу (мастер: кнопка «Пауза»).</summary>
    public void Pause() => _paused = true;
    /// <summary>Снять с паузы.</summary>
    public void Resume() => _paused = false;
    /// <summary>Чтение на паузе.</summary>
    public bool IsPaused => _paused;

    /// <summary>
    /// Перечислить открытые вкладки с распознанными веб-чатами. null-список
    /// в ответе обрабатываем молча — диагностика причины в
    /// <see cref="DiagnoseAsync"/>.
    /// </summary>
    public async Task<List<BrowserConversationTarget>> ListTargetsAsync(
        CancellationToken ct)
    {
        var resp = await _relay.SendAsync("tabs", new JsonObject(), ct).ConfigureAwait(false);
        var result = new List<BrowserConversationTarget>();
        var tabs = resp?["tabs"] as JsonArray;
        if (tabs == null) return result;
        foreach (var t in tabs)
        {
            var id = t?["id"]?.GetValue<string>() ?? "";
            var url = t?["url"]?.GetValue<string>() ?? "";
            var title = t?["title"]?.GetValue<string>() ?? "";
            var provider = MatchProvider(url);
            if (provider == null) continue;
            result.Add(new BrowserConversationTarget(
                id, url, title, provider.Value.ProviderId, provider.Value.Label));
        }
        return result;
    }

    /// <summary>
    /// Честная диагностика для мастера: null → всё ок; строка — что именно
    /// недоступно (релей, расширение, подходящие вкладки).
    /// </summary>
    public async Task<string?> DiagnoseAsync(CancellationToken ct)
    {
        try
        {
            var available = await _relay.IsAvailableAsync(ct).ConfigureAwait(false);
            if (!available)
            {
                var reason = (_relay as IBrowserRelayDiagnostics)?.LastUnavailableReason;
                return string.IsNullOrWhiteSpace(reason)
                    ? "Browser Relay недоступен — подключите расширение Buddy в Chrome/Edge"
                    : reason;
            }
            var targets = await ListTargetsAsync(ct).ConfigureAwait(false);
            if (targets.Count == 0)
            {
                var connected = (_relay as IBrowserRelayDiagnostics)?.ExtensionConnected == true;
                return connected
                    ? "Нет открытых вкладок с поддерживаемыми чатами (Qwen, DeepSeek, Perplexity, Gemini, ChatGPT, Claude)"
                    : "Вкладки не видны: расширение Buddy не подключено к браузеру (либо открытый браузер недоступен CDP)";
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"Browser Relay: {ex.Message}";
        }
    }

    /// <summary>
    /// Прочитать диалог вкладки: постраничный проход вверх по истории с
    /// склейкой текста по перекрытию, затем эвристический разбор на реплики.
    /// Ошибки чтения — исключения с текстом причины (мастер логирует и идёт дальше).
    /// </summary>
    public async Task<ImportedConversation> ExtractAsync(
        BrowserConversationTarget target, CancellationToken ct)
    {
        var conv = new ImportedConversation
        {
            Source = ImportSourceKind.Browser,
            Provider = target.ProviderId,
            ExternalId = ExternalIdFor(target),
            Title = string.IsNullOrWhiteSpace(target.Title) ? target.ProviderLabel : target.Title,
            SourceUrl = target.Url,
        };

        var merged = "";
        var prev = "";
        for (var page = 0; page < MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            while (_paused) await Task.Delay(120, ct).ConfigureAwait(false);

            var snap = await SendOrThrow("snapshot",
                new JsonObject { ["tab"] = target.TabId }, ct).ConfigureAwait(false);
            var text = snap?["text"]?.GetValue<string>() ?? "";
            var url = snap?["url"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(url)) conv.SourceUrl = url;
            var title = snap?["title"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(title)) conv.Title = title!;

            if (text.Length == 0)
            {
                if (page == 0)
                    throw new InvalidOperationException(
                        "страница не отдаёт текст (возможно, вкладка на экране входа или ограничена)");
                break;
            }
            if (page > 0 && text == prev) break;          // верх истории — текст не меняется
            merged = Stitch(prev: merged, next: text);
            prev = text;

            if (page >= MaxPages - 1) break;
            // Прокрутка вверх: вкладки чатов лениво догружают историю.
            await SendOrThrow("act", new JsonObject
            {
                ["tab"] = target.TabId,
                ["action"] = "scroll",
                ["direction"] = "up",
                ["amount"] = 1500,
            }, ct).ConfigureAwait(false);
            await Task.Delay(PageDelay, ct).ConfigureAwait(false);
        }

        if (merged.Trim().Length < MinTextChars)
            throw new InvalidOperationException(
                $"мало текста на странице ({merged.Trim().Length} симв.) — вероятно, это не открытый диалог");

        conv.Messages = (TextParser ?? ParseSnapshotText)(merged, conv.SourceUrl);
        conv.StartedAtUtc = DateTime.UtcNow;
        conv.EndedAtUtc = DateTime.UtcNow;
        if (conv.Messages.Count == 0)
            conv.Warnings.Add("реплики не распознаны эвристикой — импортируется как одна реплика");
        return conv;
    }

    /// <summary>external_id вкладки: стабильный id диалога из URL
    /// (последний сегмент path) + host; параметры запроса отсекаем.</summary>
    public static string ExternalIdFor(BrowserConversationTarget t)
    {
        try
        {
            var u = new Uri(t.Url);
            var seg = u.AbsolutePath.Trim('/').Replace('/', '-');
            return $"{u.Host}:{(seg.Length > 0 ? seg : "home")}";
        }
        catch
        {
            return $"{t.ProviderId}:{t.Url.GetHashCode(StringComparison.Ordinal):x8}";
        }
    }

    private async Task<JsonObject?> SendOrThrow(string command, JsonObject args,
        CancellationToken ct)
    {
        var resp = await _relay.SendAsync(command, args, ct).ConfigureAwait(false);
        if (resp == null)
            throw new InvalidOperationException("Browser Relay вернул пустой ответ");
        if (resp["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && !ok)
            throw new InvalidOperationException(
                (string?)resp["error"] ?? "команда браузерного бэкенда не выполнена");
        return resp;
    }

    /// <summary>Склейка двух страниц по максимальному перекрытию суффикс↔префикс;
    /// без перекрытия — конкатенация через разрыв строки.</summary>
    internal static string Stitch(string prev, string next)
    {
        if (prev.Length == 0) return next;
        if (next.Length == 0) return prev;
        // Полное перекрытие (страница не проскроллилась/повтор).
        if (prev == next) return prev;
        var max = Math.Min(prev.Length, next.Length);
        for (var k = max; k >= 64; k--)
        {
            if (prev.AsSpan(prev.Length - k).SequenceEqual(next.AsSpan(0, k)))
                return prev + next[k..];
        }
        // Частичное перекрытие по линиям: хвост prev находим внутри next и
        // склеиваем вокруг него (новый фрагмент истории лежит выше перекрытия,
        // хвост next ниже — при idx==0 prev целиком внутри next).
        var tail = prev.Length > 4000 ? prev[^4000..] : prev;
        var needle = tail[^Math.Min(200, tail.Length)..];
        var idx = next.IndexOf(needle, StringComparison.Ordinal);
        if (idx >= 0) return next[..idx] + prev + next[(idx + needle.Length)..];
        return next + "\n" + prev; // перекрытия нет: страница выше — раньше по истории
    }

    /// <summary>
    /// Эвристический разбор плоского текста snapshot на реплики. Маркеры ролей
    /// («You», «Вы», «ChatGPT», «Claude», «DeepSeek», «Qwen», «Gemini»,
    /// «Perplexity», «Assistant», «Answer») на отдельной строке задают границы;
    /// без маркеров — чередование блоков (user/assistant) — лучше, чем монолит.
    /// </summary>
    public static List<ImportedMessage> ParseSnapshotText(string text, string? url)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var blocks = new List<ImportedMessage>();
        var sb = new StringBuilder();
        string? role = null;

        static string? RoleOf(string line, string? url)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.Length > 40) return null;
            if (t is "You" or "Вы" or "User" or "Me" or "Пользователь") return "user";
            if (t is "Assistant" or "Answer" or "Ответ" or "AI" or "Bot")
                return "assistant";
            if (url != null)
            {
                var host = "";
                try { host = new Uri(url).Host; } catch { }
                var label = KnownProviders
                    .FirstOrDefault(p => host.Contains(p.HostFragment,
                        StringComparison.OrdinalIgnoreCase)).Label;
                if (label != null && t.Equals(label, StringComparison.OrdinalIgnoreCase))
                    return "assistant";
            }
            return null;
        }

        void Flush()
        {
            var t = sb.ToString().Trim();
            sb.Clear();
            if (t.Length == 0) return;
            var r = role ?? (blocks.Count == 0 ? "user"
                : blocks[^1].IsUser ? "assistant" : "user");
            if (blocks.Count > 0 && blocks[^1].Role == r)
                blocks[^1] = blocks[^1] with { Text = blocks[^1].Text + "\n" + t };
            else
                blocks.Add(new ImportedMessage(r, t));
            role = null;
        }

        var blankRun = 0;
        foreach (var raw in lines)
        {
            var marker = RoleOf(raw, url);
            if (marker != null) { Flush(); role = marker; blankRun = 0; continue; }
            if (raw.Trim().Length == 0)
            {
                if (++blankRun >= 2 && sb.Length > 0) Flush();
                continue;
            }
            blankRun = 0;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(raw.TrimEnd());
        }
        Flush();
        return blocks;
    }
}
