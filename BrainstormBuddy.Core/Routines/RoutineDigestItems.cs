using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Routines;

/// <summary>
/// Детерминированный дедуп-контракт мониторинг-рутин (opt-in
/// <see cref="ScheduledRoutine.DedupEnabled"/>): модель отвечает списком
/// «одна строка — один элемент» вида <c>- [название](https://url) — детали</c>
/// (прямой публичный URL элемента — его стабильный ключ). Хост сам парсит
/// элементы, канонизирует URL (регистр схемы/хоста, дефолтный порт, хвостовой
/// слэш, известные трекинг-параметры — НЕ «любые» параметры), фильтрует
/// по <c>routine_seen_items</c> и собирает дайджест только из свежих — повтор
/// не уйдёт, даже если модель проигнорировала инструкции. Заголовки (# …) и
/// пустые строки терпимы (вырезаются из дайджеста), любая другая не-элементная
/// строка — нарушение формата с actionable-ошибкой.
/// </summary>
public static class RoutineDigestItems
{
    /// <summary>Верхняя граница элементов в одном доставленном дайджесте —
    /// отчёт остаётся компактным; остаток НЕ помечается seen и уйдёт следом.</summary>
    public const int MaxDeliveredItems = 20;

    /// <summary>Один разобранный элемент дайджеста.</summary>
    /// <param name="Line">Исходная строка (trimmed) — её возвращаем в дайджест.</param>
    /// <param name="ItemKey">Канонический ключ (см. <see cref="CanonicalItemKey"/>).</param>
    /// <param name="Title">Текст markdown-ссылки (null — голый URL).</param>
    /// <param name="Url">Канонический URL элемента (для seen-списка/промпта).</param>
    public sealed record Item(string Line, string ItemKey, string? Title, string Url)
    {
        /// <summary>Отметка для routine_seen_items.</summary>
        public RoutineSeenItem ToSeenItem() => new(ItemKey, Title, Url);
    }

    /// <summary>Нарушение формата: номер строки (1-based), её текст и причина.</summary>
    public sealed record Violation(int LineNumber, string Line, string Reason);

    /// <summary>Результат разбора вывода модели.</summary>
    public sealed record ParseResult(IReadOnlyList<Item> Items, IReadOnlyList<Violation> Violations)
    {
        public bool HasViolations => Violations.Count > 0;
    }

    /// <summary>Известные трекинг-параметры (ТОЛЬКО общеизвестные трекеры —
    /// «ref»/«id»/прочие содержательные параметры не трогаем: не сливаем
    /// разные элементы). Имена сравниваются без учёта регистра.</summary>
    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "gclsrc", "dclid", "wbraid", "gbraid", "msclkid",
        "ttclid", "twclid", "li_fat_id", "mc_cid", "mc_eid", "igshid",
        "yclid", "vero_id", "wickedid", "mibextid", "_ga", "_gl",
    };

    private static readonly Regex BulletRe = new(
        @"^\s*(?:[-*+]|\d{1,3}[.)])\s+(?<body>\S.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MdLinkRe = new(
        @"\[(?<t>[^\]\n]*)\]\(\s*(?<u>https?://[^\s)>]+)[^)]*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BareUrlRe = new(
        @"https?://[^\s<>""'\)\]]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Канонический ключ публичного URL: нижний регистр схемы и хоста, без
    /// дефолтного порта, без хвостового слэша пути, без известных
    /// трекинг-параметров, оставшиеся параметры отсортированы; фрагмент
    /// сохраняется (разные якоря — разные элементы). null — не абсолютный
    /// http/https URL.
    /// </summary>
    public static string? CanonicalItemKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https")) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.Length == 0) return null;

        var port = uri.IsDefaultPort
            ? ""
            : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        var rawPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var path = rawPath.StartsWith('/') ? rawPath : "/" + rawPath;
        while (path.Length > 1 && path.EndsWith('/'))
            path = path[..^1];
        var query = CanonicalQuery(uri.Query);
        var fragment = uri.GetComponents(UriComponents.Fragment, UriFormat.UriEscaped);

        var key = scheme + "://" + host + port + path + query;
        return fragment.Length == 0 ? key : key + "#" + fragment;
    }

    private static bool IsTrackingParam(string name) =>
        name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase)
        || TrackingParams.Contains(name);

    private static string CanonicalQuery(string query)
    {
        if (string.IsNullOrEmpty(query)) return "";
        var raw = query[0] == '?' ? query[1..] : query;
        var kept = new List<(string Name, string Pair)>();
        foreach (var part in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var name = Uri.UnescapeDataString(eq >= 0 ? part[..eq] : part);
            if (IsTrackingParam(name)) continue;
            kept.Add((name, part));
        }
        if (kept.Count == 0) return "";
        kept.Sort(static (a, b) =>
        {
            var c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Pair, b.Pair, StringComparison.Ordinal);
        });
        var sb = new StringBuilder("?");
        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0) sb.Append('&');
            sb.Append(kept[i].Pair);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Разобрать вывод модели по контракту «одна строка — один элемент».
    /// Пустые строки и заголовки <c>#</c> пропускаются (в дайджест не входят);
    /// элемент — буллет (<c>-/*/+</c> или <c>1.</c>) с markdown-ссылкой
    /// <c>[t](url)</c> или голым http(s)-URL. Дубли по каноническому ключу в
    /// рамках одного вывода схлопываются к первому вхождению.
    /// </summary>
    public static ParseResult Parse(string? output)
    {
        var items = new List<Item>();
        var violations = new List<Violation>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        if (output == null)
            return new ParseResult(items, violations);

        var lines = output.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#')) continue; // заголовок — терпимо, в дайджест не входит

            var bullet = BulletRe.Match(line);
            if (!bullet.Success)
            {
                violations.Add(new(i + 1, line,
                    "not a list item — expected '- [title](https://url)'"));
                continue;
            }

            var body = bullet.Groups["body"].Value;
            string? title = null;
            string? rawUrl = null;
            var link = MdLinkRe.Match(body);
            if (link.Success)
            {
                title = link.Groups["t"].Value.Trim();
                rawUrl = link.Groups["u"].Value;
            }
            else
            {
                var bare = BareUrlRe.Match(body);
                if (bare.Success)
                    rawUrl = TrimBareUrl(bare.Value);
            }
            if (rawUrl == null)
            {
                violations.Add(new(i + 1, line, "list item without http(s) link"));
                continue;
            }
            if (title != null && title.Length == 0) title = null;

            var key = CanonicalItemKey(rawUrl);
            if (key == null)
            {
                violations.Add(new(i + 1, line, "link is not an absolute http(s) URL"));
                continue;
            }
            if (!seenKeys.Add(key)) continue; // внутрипрогонный дубль — не второй элемент
            items.Add(new(line, key, title, key));
        }
        return new(items, violations);
    }

    /// <summary>Голый URL: обрезка типичной пунктуации хвоста и непарной ')'.</summary>
    private static string TrimBareUrl(string url)
    {
        var u = url.TrimEnd('.', ',', ';', ':', '!', '?', '"', '\'');
        while (u.EndsWith(')') && u.Count(c => c == '(') < u.Count(c => c == ')'))
            u = u[..^1].TrimEnd('.', ',', ';', ':', '!', '?');
        return u;
    }

    /// <summary>Собрать дайджест для доставки: только строки свежих элементов,
    /// порядок сохраняется, без заголовков и прочего мусора модели.</summary>
    public static string BuildDigest(IEnumerable<Item> items) =>
        string.Join('\n', items.Select(i => i.Line));

    /// <summary>Компактное описание нарушений для журнала (не более 3 строк —
    /// журнальное поле остаётся коротким).</summary>
    public static string DescribeViolations(IReadOnlyList<Violation> violations)
    {
        var sb = new StringBuilder();
        foreach (var v in violations.Take(3))
        {
            if (sb.Length > 0) sb.Append("; ");
            sb.Append("line ").Append(v.LineNumber.ToString(CultureInfo.InvariantCulture))
              .Append(": ").Append(v.Reason);
        }
        if (violations.Count > 3)
            sb.Append("; +").Append((violations.Count - 3).ToString(CultureInfo.InvariantCulture))
              .Append(" more");
        return sb.ToString();
    }
}
