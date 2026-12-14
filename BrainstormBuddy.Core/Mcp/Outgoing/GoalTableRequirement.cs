using System.Text.Json;
using System.Text.RegularExpressions;
using BrainstormBuddy.Markdown;
using BrainstormBuddy.Tools.Impl;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace BrainstormBuddy.Core.Mcp.Outgoing;

/// <summary>Check explicit shopping-table requirements against pages read in this goal, not against the model's status marker.</summary>
public sealed partial class GoalTableRequirement
{
    private const int MaxReceipts = 256;
    // Weak bot-wall markers only condemn a short page: inside a long product
    // card "protected by reCAPTCHA" is a footer mention, not a wall.
    private const int ShortPageChars = 3000;
    private readonly HashSet<string> _pages = new(StringComparer.Ordinal);
    private const int MaxExcerptChars = 1200;
    private const int MaxEvidencePages = 32;
    private readonly Dictionary<string, string> _evidence = new(StringComparer.Ordinal);
    private readonly int _minimum;
    private readonly bool _browserBound;

    private GoalTableRequirement(int minimum, bool browserBound) => (_minimum, _browserBound) = (minimum, browserBound);

    public static GoalTableRequirement? FromGoal(string text)
    {
        if (!Shopping().IsMatch(text) || !TableMention().IsMatch(text)) return null;
        var min = Minimum().Match(text);
        return min.Success && int.TryParse(min.Groups[1].Value, out var count) && count is > 0 and <= MaxReceipts
            ? new(count, BrowserChannel().IsMatch(text)) : null;
    }

    public string ModelInstructions => $"To finish, provide a Markdown table with at least {_minimum} distinct product rows. " +
        "Each row must link directly to the exact product page you read, not a search, category, or redirect link. " +
        "Read the requested details and reviews before using the row. Say when a certificate is not published; do not infer one. " +
        "Keep your current verified candidates and their links in each checkpoint; do not repeat already finished work.";

    internal IEnumerable<KeyValuePair<string, string>> PageEvidence => _evidence;

    internal void ObserveBrowserRead(string name, string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            switch (name)
            {
                case "browser_open":
                case "browser_snapshot":
                    ObserveBrowserReceipt(doc.RootElement);
                    break;
                // A goal explicitly demanding Chrome/the browser keeps read proof bound
                // to browser receipts; plain web_fetch reads do not satisfy it.
                case "web_fetch" when !_browserBound:
                    ObserveFetchReceipt(doc.RootElement);
                    break;
            }
        }
        catch (JsonException) { }
    }

    private void ObserveBrowserReceipt(JsonElement root)
    {
        if (!root.TryGetProperty("relay", out var relay) || relay.ValueKind != JsonValueKind.Object ||
            !relay.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
            relay.TryGetProperty("unreadable", out var unreadable) && unreadable.ValueKind == JsonValueKind.True ||
            NormalizeProductUrl(url.GetString()) is not { } key) return;
        // A link list, navigation-only receipt or empty keyword window does not prove the page was read.
        var body = ReadText(relay);
        if (body == null && relay.TryGetProperty("windows", out var windows) && windows.ValueKind == JsonValueKind.Array)
        {
            foreach (var window in windows.EnumerateArray())
                if ((body = ReadText(window)) != null) break;
        }
        if (body != null) AddPage(key, body);

        static string? ReadText(JsonElement node) => node.ValueKind == JsonValueKind.Object &&
            node.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String &&
            UnwrapUntrusted(text.GetString()) is { } visible && !string.IsNullOrWhiteSpace(visible) &&
            !LooksLikeBotWall(visible) ? visible : null;
    }

    // web_fetch receipt: {url,status,content_type,text,truncated,tainted}; url is the final
    // same-origin redirect target. Only a successful public response carrying readable text
    // proves the page was read: HTTP errors, empty bodies, non-text media and anti-bot walls
    // earn no receipt — the wall is not bypassed, it simply does not count.
    private void ObserveFetchReceipt(JsonElement root)
    {
        if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Number ||
            !status.TryGetInt32(out var code) || code is < 200 or > 299 ||
            !root.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
            NormalizeProductUrl(url.GetString()) is not { } key ||
            !root.TryGetProperty("content_type", out var type) || type.ValueKind != JsonValueKind.String ||
            UnwrapUntrusted(type.GetString())?.Trim() is not { Length: > 0 } media || !ReadableMediaType(media) ||
            !root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
            UnwrapUntrusted(text.GetString()) is not { } body || string.IsNullOrWhiteSpace(body) ||
            LooksLikeBotWall(body)) return;
        AddPage(key, body);
    }

    private void AddPage(string key, string body)
    {
        if (_pages.Count >= MaxReceipts && !_pages.Contains(key)) return;
        _pages.Add(key);
        if (_evidence.TryGetValue(key, out var prior))
        {
            if (prior.Length >= MaxExcerptChars || prior.Contains(body, StringComparison.Ordinal)) return;
            var left = MaxExcerptChars - prior.Length - 1;
            if (left > 0) _evidence[key] = prior + "\n" + (body.Length <= left ? body : body[..left]);
        }
        else if (_evidence.Count < MaxEvidencePages)
            _evidence[key] = body.Length <= MaxExcerptChars ? body : body[..MaxExcerptChars];
    }

    private static bool ReadableMediaType(string media) =>
        media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        media.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

    // SpaceToolPolicy wraps free-text fields in <untrusted_data> before the loop sees them.
    private static string? UnwrapUntrusted(string? value)
    {
        if (value == null || !value.StartsWith("<untrusted_data ", StringComparison.Ordinal)) return value;
        var start = value.IndexOf('>');
        return start < 0 ? value
            : value[(start + 1)..].Replace("</untrusted_data>", "", StringComparison.Ordinal);
    }

    private static bool LooksLikeBotWall(string text) =>
        BotWall().IsMatch(text) || text.Length <= ShortPageChars && BotWallWeak().IsMatch(text);

    public (int Confirmed, int Required) CountVerifiedRows(string answer)
    {
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in MarkdownSupport.Parse(answer).Descendants<Table>().SelectMany(t => t.OfType<TableRow>()))
        {
            if (row.IsHeader) continue;
            foreach (var link in row.Descendants<LinkInline>())
            {
                if (!link.IsImage && NormalizeProductUrl(link.Url) is { } key && _pages.Contains(key) && confirmed.Add(key))
                    break; // one product per row; duplicate links and code samples don't count
            }
        }
        return (confirmed.Count, _minimum);
    }

    private static string? NormalizeProductUrl(string? url)
    {
        if (url is not { Length: > 0 and <= 3000 } || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath.Trim('/').Length == 0 ||
            (ListingPath().IsMatch(uri.AbsolutePath) && !CatalogDetailPath().IsMatch(uri.AbsolutePath)) ||
            SecretRedactor.MaskText(url) != url) return null;
        var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        // Ozon appends a share parameter when opening product links. Preserve
        // other parameters: on some sites the query identifies the product.
        if ((uri.Host is "ozon.ru" or "www.ozon.ru") &&
            uri.AbsolutePath.StartsWith("/product/", StringComparison.Ordinal) && query.Length > 0)
        {
            var kept = query.Split('&').Where(part => !part.StartsWith("sh=", StringComparison.Ordinal));
            query = string.Join('&', kept);
            return uri.GetLeftPart(UriPartial.Path) + (query.Length == 0 ? "" : "?" + query);
        }
        return uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
    }

    [GeneratedRegex(@"(?:товар|карточк|позиц|\bproducts?\b|\bitems?\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Shopping();
    [GeneratedRegex(@"(?:таблиц|\btable\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableMention();
    [GeneratedRegex(@"(?:минимум|не\s+менее|хотя\s+бы|at\s+least|minimum(?:\s+of)?)\s+(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Minimum();
    [GeneratedRegex(@"(?:^|/)(?:search|catalog|category|categories)(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListingPath();

    // Numeric catalog records with an explicit detail page are not category listings.
    [GeneratedRegex(@"(?:^|/)catalog/[0-9]+/detail\.aspx/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CatalogDetailPath();

    // The goal naming the reading channel: an explicit Chrome/browser demand.
    [GeneratedRegex(@"(?:\bchrome\b|\bchromium\b|\bbrowser\b|браузер|\bхром(?:ом|а|е|у|ы)?\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrowserChannel();
    // Strong challenge phrases never appear inside real product content.
    [GeneratedRegex(@"(?:не\s+робот|not\s+a\s+robot|are\s+you\s+(?:a\s+)?robot|(?:verify|confirm)\s+(?:you\s+are|that\s+you\s+are|you're)\s+(?:a\s+)?human|checking\s+your\s+browser|ddos[-\s]?guard|antibot|attention\s+required|smartcaptcha|showcaptcha)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BotWall();
    // Weak markers: captcha/denied/Cloudflare text only counts as a wall on a short page.
    [GeneratedRegex(@"(?:captcha|капч|\baccess\s+denied\b|доступ\s+(?:запрещ|огранич)|\bforbidden\b|cloudflare)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BotWallWeak();
}
