using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.WebSearch;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// SSRF-гард для web_fetch: блок loopback/private/link-local/reserved,
/// не более 2 редиректов и только внутри исходного origin. Проверки выполняются
/// до запроса — это safety, а не policy.
/// </summary>
internal static class WebFetchGuard
{
    public const int MaxRedirects = 2;
    public const int MaxBodyChars = 32 * 1024;

    /// <summary>Заблокирован ли адрес (literal IP или результат DNS).</summary>
    public static bool IsBlockedAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
        if (ip.IsIPv6Teredo || ip.IsIPv6Multicast) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;     // fe80::/10
            if (b[0] is 0xFC or 0xFD) return true;                      // fc00::/7
            if (ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6Loopback)) return true;
            return false;
        }
        var v4 = ip.GetAddressBytes();
        return v4[0] switch
        {
            0 => true,                                     // 0.0.0.0/8
            10 => true,                                    // 10/8
            127 => true,                                   // loopback
            169 when v4[1] == 254 => true,                 // link-local
            172 when v4[1] is >= 16 and <= 31 => true,     // 172.16/12
            192 when v4[1] == 168 => true,                 // 192.168/16
            100 when v4[1] is >= 64 and <= 127 => true,    // CGNAT 100.64/10
            198 when v4[1] is 18 or 19 => true,            // benchmark
            _ => v4[0] >= 224,                             // multicast + reserved
        };
    }

    /// <summary>
    /// Проверка URL до запроса. null → разрешено. Хост, не разрешившийся в DNS,
    /// пропускаем: реальный сокет сам упадёт, а тестовый handler не нуждается в DNS.
    /// </summary>
    public static async Task<string?> CheckAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return "only http/https URLs are allowed";
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "URLs with user info are not allowed";
        if (BuddySearchRouting.ReservedApi(uri)) return "Use the configured XMLStock search tool, not a raw provider endpoint.";

        if (IPAddress.TryParse(uri.Host, out var literal))
            return IsBlockedAddress(literal) ? "blocked address range" : null;

        try
        {
            var addrs = await Dns.GetHostAddressesAsync(uri.Host, ct).ConfigureAwait(false);
            if (addrs.Any(IsBlockedAddress))
                return "host resolves to a blocked address range";
        }
        catch (SocketException) { /* дальше решит сам HttpClient */ }
        catch (OperationCanceledException) { throw; }
        return null;
    }

    public static bool SameOrigin(Uri a, Uri b)
        => a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase)
        && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase)
        && EffectivePort(a) == EffectivePort(b);

    private static int EffectivePort(Uri u)
        => u.IsDefaultPort ? (u.Scheme == Uri.UriSchemeHttps ? 443 : 80) : u.Port;
}

/// <summary>
/// GET → текст ≤32КБ с SSRF-гардом. HttpMessageHandler инжектируется для тестов;
/// авто-redirect выключен в handler'е, редиректы ведём вручную.
/// </summary>
public sealed class WebFetchTool : BuddyToolBase
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int MaxHtmlScanChars = 384 * 1024;
    private const RegexOptions HtmlOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex HiddenHtml = new(
        @"<!--[\s\S]*?(?:-->|$)|<head\b[^>]*>[\s\S]*?(?:</head\s*>|$)|<script\b[^>]*>[\s\S]*?(?:</script\s*>|$)|<style\b[^>]*>[\s\S]*?(?:</style\s*>|$)|<template\b[^>]*>[\s\S]*?(?:</template\s*>|$)", HtmlOptions);
    private static readonly Regex HtmlTags = new(
        @"(?<line><(?:br\b|/(?:p|div|li|tr|h[1-6]|section|article|dt|dd|header|footer|nav)\b)[^>]*>)|<[^<>]+>", HtmlOptions);
    private static readonly Regex AnchorHtml = new(
        @"<a\b(?:[^>]*?\s)?href\s*=\s*(?:""(?<href>[^""]*)""|'(?<href>[^']*)'|(?<href>[^\s>]+))[^>]*>(?<body>.*?)</a>",
        HtmlOptions | RegexOptions.Singleline);
    private static readonly Regex BlockTagHtml = new(
        @"<(?:div|p|h[1-6]|li|tr|section|article)\b", HtmlOptions);
    private static readonly Regex ExcessSpace = new(@"[^\S\n]+|\n(?:[ \t]*\n)+", RegexOptions.NonBacktracking);
    private static readonly Regex InlineSpace = new(@"\s+", RegexOptions.NonBacktracking);

    private readonly HttpMessageHandler? _handler;
    private readonly HttpClient? _client;

    public WebFetchTool(HttpMessageHandler? handler = null) : base(
        "web.fetch", "web_fetch",
        "Fetch an HTTP/HTTPS URL and return readable page text. Scripts and styles are not executed. Use this to verify a primary source; if a field is absent, say so instead of repeatedly fetching unrelated pages.",
        BuddyToolGroup.Web, BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["url"] = Prop("string", "http/https URL to fetch."),
        }, "url"))
    {
        _handler = handler;
        if (handler != null)
            _client = new HttpClient(handler, disposeHandler: false) { Timeout = RequestTimeout };
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (context.TurnState?.SearchChoice.Source == BuddySearchSource.Browser || BuddySearchRouting.PrivateBrowser(BuddySearchRouting.Intent(context.TurnState)))
            return SafetyDenied("personal-browser-requested", "Use the connected personal browser, not HTTP fetch.");
        var urlArg = GetString(arguments, "url");
        if (string.IsNullOrWhiteSpace(urlArg))
            return InvalidArgs("url is required");
        if (!Uri.TryCreate(urlArg.Trim(), UriKind.Absolute, out var uri))
            return InvalidArgs("url is not a valid absolute URI");

        var deny = await WebFetchGuard.CheckAsync(uri, ct).ConfigureAwait(false);
        if (deny != null)
            return SafetyDenied("ssrf-blocked", deny);

        // Без инжектированного handler'а — свой HttpClient без следования
        // редиректам: дальше редиректы ведём вручную под контролем гарда.
        using var owned = _client == null
            ? new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            }) { Timeout = RequestTimeout }
            : null;
        var http = _client ?? owned!;

        var redirects = 0;
        var current = uri;
        try
        {
            while (true)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(RequestTimeout);

                using var resp = await http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                var code = (int)resp.StatusCode;

                if (code is >= 300 and < 400 && resp.Headers.Location != null)
                {
                    if (++redirects > WebFetchGuard.MaxRedirects)
                        return SafetyDenied("ssrf-blocked", "too many redirects");
                    var next = new Uri(current, resp.Headers.Location);
                    if (!WebFetchGuard.SameOrigin(current, next))
                        return SafetyDenied("ssrf-blocked", "redirect left the original origin");
                    var reDeny = await WebFetchGuard.CheckAsync(next, ct).ConfigureAwait(false);
                    if (reDeny != null)
                        return SafetyDenied("ssrf-blocked", reDeny);
                    current = next;
                    continue;
                }

                var contentType = resp.Content.Headers.ContentType;
                var isHtml = contentType?.MediaType is { } mediaType &&
                    (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));
                var scanLimit = isHtml ? MaxHtmlScanChars : WebFetchGuard.MaxBodyChars;
                var text = await ReadBoundedAsync(resp, ResolveEncoding(contentType?.CharSet), scanLimit, linked.Token).ConfigureAwait(false);
                var truncated = text.Length > scanLimit;
                if (truncated) text = Cut(text, scanLimit);
                if (isHtml) text = ReadableHtml(text, current);
                if (text.Length > WebFetchGuard.MaxBodyChars)
                {
                    text = Cut(text, WebFetchGuard.MaxBodyChars);
                    truncated = true;
                }

                return BuddyToolResult.Success(new JsonObject
                {
                    ["url"] = current.ToString(),
                    ["status"] = code,
                    ["content_type"] = contentType?.MediaType ?? "",
                    ["text"] = text,
                    ["truncated"] = truncated,
                    ["tainted"] = true,
                });
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BuddyToolResult(BuddyToolResultKind.Timeout,
                ErrorCode: "fetch-timeout", UserMessage: "request timed out");
        }
        catch (HttpRequestException ex)
        {
            return Fail("fetch-failed", ex.Message);
        }
    }

    private static async Task<string> ReadBoundedAsync(
        HttpResponseMessage resp, Encoding encoding, int limit, CancellationToken ct)
    {
        // Читаем порциями и останавливаемся сразу за лимитом — ответ может быть гигабайтным.
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[16 * 1024];
        var sb = new StringBuilder(Math.Min(limit, 16 * 1024));
        var decoder = encoding.GetDecoder();
        var chars = new char[buf.Length * 2];
        while (true)
        {
            var read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read == 0) break;
            var produced = decoder.GetChars(buf, 0, read, chars, 0);
            sb.Append(chars, 0, produced);
            if (sb.Length > limit)
                break;
        }
        return sb.ToString();
    }

    private static string Cut(string text, int limit) => text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];

    private static string ReadableHtml(string html, Uri baseUri)
    {
        var cleaned = HiddenHtml.Replace(html, " ");
        var sb = new StringBuilder(Math.Min(cleaned.Length, WebFetchGuard.MaxBodyChars));
        var pos = 0;
        foreach (Match m in AnchorHtml.Matches(cleaned))
        {
            if (m.Index > pos)
                sb.Append(StripTagsAndDecode(cleaned[pos..m.Index]));
            var body = m.Groups["body"].Value;
            var formatted = TryFormatAnchor(m.Groups["href"].Value, body, baseUri);
            if (formatted != null)
            {
                if (formatted.Length > 0)
                {
                    var isBlock = BlockTagHtml.IsMatch(body);
                    if (isBlock && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                    sb.Append(formatted);
                    sb.Append(isBlock ? '\n' : ' ');
                }
            }
            else
            {
                sb.Append(StripTagsAndDecode(body));
            }
            pos = m.Index + m.Length;
        }
        if (pos < cleaned.Length)
            sb.Append(StripTagsAndDecode(cleaned[pos..]));
        return ExcessSpace.Replace(sb.ToString(), match => match.Value[0] == '\n' ? "\n" : " ").Trim();
    }

    private static string StripTagsAndDecode(string fragment)
    {
        var text = HtmlTags.Replace(fragment, match => match.Groups["line"].Success ? "\n" : " ");
        return WebUtility.HtmlDecode(text);
    }

    private static string? TryFormatAnchor(string rawHref, string body, Uri baseUri)
    {
        var href = WebUtility.HtmlDecode(rawHref).Trim();
        if (href.Length == 0 || href.StartsWith('#')
            || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Uri.TryCreate(baseUri, href, out var resolved)
            || (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps))
            return null;
        var label = InlineSpace.Replace(StripTagsAndDecode(body), " ").Trim();
        if (label.Length == 0) return "";
        var url = resolved.AbsoluteUri.Replace(")", "%29", StringComparison.Ordinal);
        if (label.Equals(url, StringComparison.OrdinalIgnoreCase)
            || label.Equals(href, StringComparison.OrdinalIgnoreCase))
            return url;
        var safeLabel = label.Replace('[', '(').Replace(']', ')');
        return $"[{safeLabel}]({url})";
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { return Encoding.GetEncoding(charset.Trim('"')); }
            catch (ArgumentException) { /* неизвестная кодировка → utf-8 */ }
        }
        return Encoding.UTF8;
    }
}

/// <summary>
/// Структурная ошибка провайдера веб-поиска: несёт Kind + ErrorCode для BuddyToolResult,
/// чтобы challenge/HTTP/нераспознанная разметка отличались от честно пустой выдачи.
/// </summary>
internal sealed class BuddyWebSearchException : Exception
{
    public BuddyWebSearchException(
        BuddyToolResultKind kind, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Code = code;
    }

    public BuddyToolResultKind Kind { get; }
    public string Code { get; }
}

/// <summary>
/// Веб-поиск без JS: POST на DDG lite endpoint; при challenge/HTTP-ошибке — DDG
/// html endpoint. Если вся DDG-цепочка недоступна — прямой GET на Bing SERP
/// (b_algo-разметка, /ck/a?u=a1-редиректы разворачиваются в целевые URL).
/// GET на DDG не используется: DDG отвечает на него anomaly-страницей
/// «Unfortunately, bots use DuckDuckGo too» (HTTP 202, challenge-form).
/// Наблюдено 2026-11-23: DDG детерминированно wall-ит TLS-фингерпринт .NET/
/// SChannel (202 anomaly cc=botnet на POST/GET, h1/h2 — все lite+html endpoint'ы),
/// тогда как Bing GET того же клиента отдаёт 200 с выдачей — отсюда Bing-резерв.
/// Challenge и неузнанная страница — структурные ошибки; Bing вызывается только
/// при Unavailable/Timeout DDG-цепочки (Unrecognized — регрессия парсера DDG).
/// </summary>
public sealed class DuckDuckGoLiteSearchProvider : IWebSearchProvider
{
    public const string DefaultEndpoint = "https://lite.duckduckgo.com/lite/";
    /// <summary>Второй DDG endpoint без JS; fallback только для endpoint'а по умолчанию.</summary>
    public const string FallbackEndpoint = "https://html.duckduckgo.com/html/";
    /// <summary>
    /// Последний резерв: прямая Bing SERP. DDG wall-ит TLS-фингерпринт .NET/SChannel
    /// (HTTP 202 anomaly «cc=botnet» на любом методе/протоколе, наблюдено 2026-11-23),
    /// при этом Bing GET той же машины отвечает 200 с выдачей b_algo.
    /// </summary>
    public const string BingEndpoint = "https://www.bing.com/search";
    /// <summary>Bing Images SERP для web_search kind="images" по бесплатному
    /// провайдеру: карточки несут метаданные m="{json}" с прямым murl.</summary>
    public const string BingImagesEndpoint = "https://www.bing.com/images/search";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly Regex AnchorRx = new(
        @"<a\s+(?<attrs>[^>]*)>(?<title>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // Сниппет ищется только по элементам, у которых class содержит токен
    // result-snippet/result__snippet: без этого внешний div матчится первым
    // и «съедает» вложенные сниппеты до проверки класса. Границы токена —
    // пробел/кавычка (начало или конец значения), как в HasClass.
    private static readonly Regex SnippetRx = new(
        @"<(?<tag>td|a|div|span)\s+[^>]*?(?<![-\w])class\s*=\s*(?:""[^""]*?(?<=[""\s])(?:result-snippet|result__snippet)(?![^\s""])[^""]*""|'[^']*?(?<=['\s])(?:result-snippet|result__snippet)(?![^\s'])[^']*'|(?:result-snippet|result__snippet)(?=[\s>]))[^>]*>(?<body>.*?)</\k<tag>>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ClassRx = new(
        @"class\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HrefRx = new(
        @"href\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UddgRx = new(
        @"[?&]uddg=(?<u>[^&]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex QueryFieldRx = new(
        @"name\s*=\s*(?:""q""|'q'|q[\s>])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TagRx = new("<[^>]+>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WhitespaceRx = new(@"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Bing SERP: органический хит — <li class="b_algo"><h2><a href="…">title</a></h2>.
    private static readonly Regex LiOpenRx = new(
        @"<li\s+(?<attrs>[^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BingTitleRx = new(
        @"<h2[^>]*>\s*<a\s+(?<attrs>[^>]*)>(?<title>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BingParagraphRx = new(
        @"<p\s*(?<attrs>[^>]*)>(?<body>.*?)</p>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // Bing-редирект https://www.bing.com/ck/a?…&u=a1<base64url целевого URL>&ntb=1
    private static readonly Regex BingURx = new(
        @"[?&]u=a1(?<u>[^&]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // Карточка Bing Images: <a class="iusc" … m="{…json…}"> (атрибут HTML-энкодирован).
    private static readonly Regex BingImageMetaRx = new(
        @"<a\b[^>]*?\bm=""(?<m>\{[^""]*\})""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Классификация страницы ответа поисковика (DDG и Bing-резерв).</summary>
    internal enum SearchPage { Results, Empty, Challenge, Unrecognized }

    private readonly string _endpoint;
    private readonly bool _isDefaultEndpoint;
    private readonly HttpMessageHandler? _handler;

    public DuckDuckGoLiteSearchProvider(string? endpoint = null, HttpMessageHandler? handler = null)
    {
        _isDefaultEndpoint = string.IsNullOrWhiteSpace(endpoint);
        _endpoint = _isDefaultEndpoint ? DefaultEndpoint : endpoint!;
        _handler = handler;
    }

    public async Task<BuddyWebSearchPage> SearchAsync(
        string query, int maxResults, CancellationToken ct)
    {
        var endpoints = _isDefaultEndpoint
            ? new[] { _endpoint, FallbackEndpoint }
            : new[] { _endpoint };

        BuddyWebSearchException? last = null;
        foreach (var endpoint in endpoints)
        {
            var uri = new Uri(endpoint, UriKind.Absolute);
            var deny = await WebFetchGuard.CheckAsync(uri, ct).ConfigureAwait(false);
            if (deny != null)
                throw new BuddyWebSearchException(
                    BuddyToolResultKind.PolicyDenied, "ssrf-blocked",
                    "search endpoint blocked: " + deny);

            string html;
            try
            {
                html = await PostAsync(uri, query, ct).ConfigureAwait(false);
            }
            catch (BuddyWebSearchException ex) when (ex.Kind is BuddyToolResultKind.Unavailable or BuddyToolResultKind.Timeout)
            {
                // challenge/HTTP/timeout одного endpoint'а — пробуем следующий DDG endpoint.
                last = ex;
                continue;
            }

            var page = TryParse(html, maxResults, out var hits);
            if (page is SearchPage.Results or SearchPage.Empty)
                return new BuddyWebSearchPage("DuckDuckGo", hits);
            if (page == SearchPage.Challenge)
            {
                last = new BuddyWebSearchException(BuddyToolResultKind.Unavailable,
                    "search-challenge",
                    "DuckDuckGo anti-bot challenge — search is temporarily unavailable");
                continue;
            }
            last = new BuddyWebSearchException(BuddyToolResultKind.ExecutorError,
                "search-unrecognized",
                "DuckDuckGo response markup not recognized — parser needs an update");
        }

        // Вся DDG-цепочка недоступна (challenge/HTTP/timeout) — реальный случай:
        // DDG детерминированно отдаёт anomaly-wall на TLS-фингерпринт .NET-клиента.
        // Bing — последний резерв того же провайдера, тот же SSRF-гард до сокета.
        if (_isDefaultEndpoint
            && last is { Kind: BuddyToolResultKind.Unavailable or BuddyToolResultKind.Timeout })
            return new BuddyWebSearchPage("Bing", await SearchBingAsync(query, maxResults, ct).ConfigureAwait(false));
        throw last!;
    }

    /// <summary>web_search kind="images" по бесплатному провайдеру: Bing Images
    /// (https://www.bing.com/images/search) — прямые URL картинок из метаданных
    /// карточек (атрибут m="{"murl":…}"). Тот же SSRF-гард до сокета.</summary>
    public async Task<IReadOnlyList<BuddyWebImageHit>?> SearchImagesAsync(
        string query, int maxResults, CancellationToken ct)
    {
        var uri = new Uri(BingImagesEndpoint + "?q=" + Uri.EscapeDataString(query), UriKind.Absolute);
        var deny = await WebFetchGuard.CheckAsync(uri, ct).ConfigureAwait(false);
        if (deny != null)
            throw new BuddyWebSearchException(
                BuddyToolResultKind.PolicyDenied, "ssrf-blocked",
                "search endpoint blocked: " + deny);

        var html = await GetAsync(uri, ct).ConfigureAwait(false);
        var page = TryParseBingImages(html, maxResults, out var hits);
        return page switch
        {
            SearchPage.Results or SearchPage.Empty => hits,
            SearchPage.Challenge => throw new BuddyWebSearchException(
                BuddyToolResultKind.Unavailable, "search-challenge",
                "Bing anti-bot challenge — image search is temporarily unavailable"),
            _ => throw new BuddyWebSearchException(
                BuddyToolResultKind.ExecutorError, "search-unrecognized",
                "Bing Images response markup not recognized — parser needs an update"),
        };
    }

    /// <summary>Карточки Bing Images: &lt;a class="iusc" … m="{json}"&gt;, где
    /// murl — прямая ссылка на файл изображения, purl — страница-источник,
    /// t — подпись. JSON в атрибуте HTML-энкодирован (&quot;).</summary>
    internal static SearchPage TryParseBingImages(
        string html, int maxResults, out IReadOnlyList<BuddyWebImageHit> hits)
    {
        hits = Array.Empty<BuddyWebImageHit>();
        if (string.IsNullOrEmpty(html)) return SearchPage.Unrecognized;
        if (LooksLikeBingChallenge(html)) return SearchPage.Challenge;

        var list = new List<BuddyWebImageHit>();
        var matches = BingImageMetaRx.Matches(html);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in matches)
        {
            if (list.Count >= maxResults) break;
            var meta = WebUtility.HtmlDecode(m.Groups["m"].Value);
            try
            {
                using var doc = JsonDocument.Parse(meta);
                var root = doc.RootElement;
                var murl = root.TryGetProperty("murl", out var mu) ? mu.GetString() : null;
                if (string.IsNullOrWhiteSpace(murl) || !seen.Add(murl)) continue;
                var purl = root.TryGetProperty("purl", out var pu) ? pu.GetString() : null;
                var title = root.TryGetProperty("t", out var t) ? t.GetString() : null;
                list.Add(new BuddyWebImageHit(
                    string.IsNullOrWhiteSpace(title) ? null : title,
                    purl ?? "", murl));
            }
            catch (JsonException) { /* битая карточка — пропускаем */ }
        }
        if (list.Count > 0)
        {
            hits = list;
            return SearchPage.Results;
        }
        return LooksLikeSearchPage(html) ? SearchPage.Empty : SearchPage.Unrecognized;
    }

    /// <summary>GET Bing SERP → те же классы страниц и хиты; SSRF-гард до запроса.</summary>
    private async Task<IReadOnlyList<BuddyWebSearchHit>> SearchBingAsync(
        string query, int maxResults, CancellationToken ct)
    {
        var uri = new Uri(BingEndpoint + "?q=" + Uri.EscapeDataString(query), UriKind.Absolute);
        var deny = await WebFetchGuard.CheckAsync(uri, ct).ConfigureAwait(false);
        if (deny != null)
            throw new BuddyWebSearchException(
                BuddyToolResultKind.PolicyDenied, "ssrf-blocked",
                "search endpoint blocked: " + deny);

        var html = await GetAsync(uri, ct).ConfigureAwait(false);
        var page = TryParseBing(html, maxResults, out var hits);
        return page switch
        {
            SearchPage.Results or SearchPage.Empty => hits,
            SearchPage.Challenge => throw new BuddyWebSearchException(
                BuddyToolResultKind.Unavailable, "search-challenge",
                "Bing anti-bot challenge — search is temporarily unavailable"),
            _ => throw new BuddyWebSearchException(
                BuddyToolResultKind.ExecutorError, "search-unrecognized",
                "Bing response markup not recognized — parser needs an update"),
        };
    }

    /// <summary>POST q (+kp=-1, DDG SafeSearch «moderate» по умолчанию) → тело ответа.</summary>
    private Task<string> PostAsync(Uri endpoint, string query, CancellationToken ct)
        => SendAsync(HttpMethod.Post, endpoint,
            new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("q", query),
                new KeyValuePair<string, string>("kp", "-1"),
            }), ct);

    /// <summary>GET → тело ответа (Bing резерв). Редиректы не следуем: тело = ошибка.</summary>
    private Task<string> GetAsync(Uri endpoint, CancellationToken ct)
        => SendAsync(HttpMethod.Get, endpoint, null, ct);

    /// <summary>
    /// Общий транспорт: SSRF-гард уже пройден вызывающим, редиректы выключены
    /// в handler'е и НЕ следуются (любой 3xx → search-http). Challenge проверяется
    /// по телу до статуса — DDG отдаёт anomaly-wall со статусом 202.
    /// </summary>
    private async Task<string> SendAsync(
        HttpMethod method, Uri endpoint, HttpContent? content, CancellationToken ct)
    {
        using var owned = _handler == null
            ? new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            }) { Timeout = RequestTimeout }
            : null;
        using var injected = _handler != null
            ? new HttpClient(_handler, disposeHandler: false) { Timeout = RequestTimeout }
            : null;
        var http = injected ?? owned!;

        using var req = new HttpRequestMessage(method, endpoint);
        if (content != null) req.Content = content;
        req.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        req.Headers.Accept.ParseAdd("text/html");

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BuddyWebSearchException(BuddyToolResultKind.Timeout,
                "search-timeout", "search request timed out");
        }
        catch (HttpRequestException ex)
        {
            throw new BuddyWebSearchException(BuddyToolResultKind.Unavailable,
                "search-http", "search request failed: " + ex.Message, ex);
        }

        using (resp)
        {
            var code = (int)resp.StatusCode;
            var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            // DDG отдаёт anomaly-wall со статусом 202 — проверяем тело до статуса.
            if (LooksLikeChallenge(html))
                throw new BuddyWebSearchException(BuddyToolResultKind.Unavailable,
                    "search-challenge",
                    $"DuckDuckGo anti-bot challenge (HTTP {code}) — search is temporarily unavailable");
            if (!resp.IsSuccessStatusCode)
                throw new BuddyWebSearchException(BuddyToolResultKind.Unavailable,
                    "search-http", $"search endpoint returned HTTP {code}");
            return html;
        }
    }

    /// <summary>
    /// Классифицирует страницу и парсит хиты. Empty — страница DDG с формой поиска
    /// без хитов (честное «ничего не найдено»); Challenge/Unrecognized — ошибки
    /// интеграции, а не пустой результат.
    /// </summary>
    internal static SearchPage TryParse(
        string html, int maxResults, out IReadOnlyList<BuddyWebSearchHit> hits)
    {
        hits = Array.Empty<BuddyWebSearchHit>();
        if (string.IsNullOrEmpty(html)) return SearchPage.Unrecognized;
        if (LooksLikeChallenge(html)) return SearchPage.Challenge;

        var anchors = AnchorRx.Matches(html);
        var snippets = SnippetRx.Matches(html);

        var list = new List<BuddyWebSearchHit>();
        var sawResultAnchor = false;
        for (var i = 0; i < anchors.Count && list.Count < maxResults; i++)
        {
            var attrs = anchors[i].Groups["attrs"].Value;
            if (!HasClass(attrs, "result-link") && !HasClass(attrs, "result__a"))
                continue;
            sawResultAnchor = true;
            var title = Clean(anchors[i].Groups["title"].Value);
            var href = ResolveResultUrl(ExtractAttr(attrs, HrefRx));
            if (title.Length == 0 || href.Length == 0) continue;
            // Сниппет ищется позиционно: после своей ссылки и до начала следующей
            // result-ссылки — индексное парирование смещалось, если у хита нет сниппета.
            var bound = NextResultAnchorIndex(html, anchors, i + 1);
            var snippet = SnippetAfter(snippets, anchors[i].Index + anchors[i].Length, bound);
            list.Add(new BuddyWebSearchHit(title, href, snippet));
        }

        if (list.Count > 0)
        {
            hits = list;
            return SearchPage.Results;
        }
        // Результатные ссылки есть, но все бракованные → разметка не та, не «пусто».
        if (sawResultAnchor) return SearchPage.Unrecognized;
        return LooksLikeSearchPage(html) ? SearchPage.Empty : SearchPage.Unrecognized;
    }

    /// <summary>
    /// Bing SERP: органические хиты — <li class="b_algo"> с <h2><a href>. Редиректные
    /// ссылки /ck/a?…&u=a1<base64url> разворачиваются в целевой URL. Challenge-копии
    /// DDG-фраз в Bing-странице не бывает — отдельная проверка b_captcha.
    /// </summary>
    internal static SearchPage TryParseBing(
        string html, int maxResults, out IReadOnlyList<BuddyWebSearchHit> hits)
    {
        hits = Array.Empty<BuddyWebSearchHit>();
        if (string.IsNullOrEmpty(html)) return SearchPage.Unrecognized;
        if (LooksLikeBingChallenge(html)) return SearchPage.Challenge;

        var list = new List<BuddyWebSearchHit>();
        var blocks = LiOpenRx.Matches(html);
        for (var i = 0; i < blocks.Count && list.Count < maxResults; i++)
        {
            var attrs = blocks[i].Groups["attrs"].Value;
            if (!HasClass(attrs, "b_algo")) continue;
            // Блок = [этот <li, следующий <li): матчи в html с границей по индексу —
            // без Substring и без риска захватить хвост следующего хита в сниппет.
            var start = blocks[i].Index;
            var end = i + 1 < blocks.Count ? blocks[i + 1].Index : html.Length;

            var title = BingTitleRx.Match(html, start);
            if (!title.Success || title.Index + title.Length > end) continue;
            var text = Clean(title.Groups["title"].Value);
            var href = ResolveBingUrl(ExtractAttr(title.Groups["attrs"].Value, HrefRx));
            if (text.Length == 0 || href.Length == 0) continue;

            string? snippet = null;
            var p = BingParagraphRx.Match(html, title.Index + title.Length);
            if (p.Success && p.Index + p.Length <= end)
            {
                var s = Clean(p.Groups["body"].Value);
                if (s.Length > 0) snippet = s;
            }
            list.Add(new BuddyWebSearchHit(text, href, snippet));
        }

        if (list.Count > 0)
        {
            hits = list;
            return SearchPage.Results;
        }
        // Поле запроса q есть и в Bing-форме → честное «пусто».
        return LooksLikeSearchPage(html) ? SearchPage.Empty : SearchPage.Unrecognized;
    }

    /// <summary>Bing-капча/JS-wall («unusual traffic», b_captcha) — не выдача.</summary>
    private static bool LooksLikeBingChallenge(string html)
        => html.IndexOf("b_captcha", StringComparison.OrdinalIgnoreCase) >= 0
        || html.IndexOf("unusual traffic", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// Bing-редирект www.bing.com/ck/a?…&u=a1<base64url цели> → целевой URL;
    /// остальное проходит как есть (прямые ссылки, протокол-относительные → https).
    /// </summary>
    private static string ResolveBingUrl(string rawHref)
    {
        var href = WebUtility.HtmlDecode(rawHref).Trim();
        if (href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && href.IndexOf("/ck/", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var um = BingURx.Match(href);
            if (um.Success)
            {
                var decoded = TryBase64UrlDecode(um.Groups["u"].Value);
                if (decoded != null && decoded.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return decoded;
            }
        }
        if (href.StartsWith("//", StringComparison.Ordinal))
            href = "https:" + href;
        return href;
    }

    /// <summary>base64url без padding → строка или null при битом payload'е.</summary>
    private static string? TryBase64UrlDecode(string value)
    {
        try
        {
            var s = value.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
            return Encoding.UTF8.GetString(Convert.FromBase64String(s));
        }
        catch (FormatException) { return null; }
    }

    /// <summary>Индекс начала следующей result-ссылки либо конец документа.</summary>
    private static int NextResultAnchorIndex(string html, MatchCollection anchors, int from)
    {
        for (var j = from; j < anchors.Count; j++)
        {
            var a = anchors[j].Groups["attrs"].Value;
            if (HasClass(a, "result-link") || HasClass(a, "result__a"))
                return anchors[j].Index;
        }
        return html.Length;
    }

    /// <summary>Текст сниппета, начавшегося в [start, bound); пустой body → null.</summary>
    private static string? SnippetAfter(MatchCollection snippets, int start, int bound)
    {
        foreach (Match s in snippets)
        {
            if (s.Index < start) continue;
            if (s.Index >= bound) break;
            var text = Clean(s.Groups["body"].Value);
            return text.Length > 0 ? text : null;
        }
        return null;
    }

    /// <summary>Anti-bot страница DDG («Unfortunately, bots use DuckDuckGo too», HTTP 202).</summary>
    private static bool LooksLikeChallenge(string html)
        => html.IndexOf("anomaly-modal", StringComparison.OrdinalIgnoreCase) >= 0
        || html.IndexOf("anomaly.js", StringComparison.OrdinalIgnoreCase) >= 0
        || html.IndexOf("challenge-form", StringComparison.OrdinalIgnoreCase) >= 0
        || html.IndexOf("bots use DuckDuckGo", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>Поисковая страница DDG: есть поле запроса q → отсутствие хитов = честное «пусто».</summary>
    private static bool LooksLikeSearchPage(string html) => QueryFieldRx.IsMatch(html);

    private static bool HasClass(string attrs, string name)
    {
        var m = ClassRx.Match(attrs);
        if (!m.Success) return false;
        foreach (var token in m.Groups["v"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (token.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string ExtractAttr(string attrs, Regex rx)
    {
        var m = rx.Match(attrs);
        return m.Success ? m.Groups["v"].Value : "";
    }

    /// <summary>HtmlDecode + развёртка DDG-редиректа //duckduckgo.com/l/?uddg=… + protocol-relative.</summary>
    private static string ResolveResultUrl(string rawHref)
    {
        var href = WebUtility.HtmlDecode(rawHref).Trim();
        if (href.StartsWith("//duckduckgo.com/l/", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("/l/", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("https://duckduckgo.com/l/", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("http://duckduckgo.com/l/", StringComparison.OrdinalIgnoreCase))
        {
            var um = UddgRx.Match(href);
            if (um.Success)
                href = Uri.UnescapeDataString(um.Groups["u"].Value);
        }
        if (href.StartsWith("//", StringComparison.Ordinal))
            href = "https:" + href;
        return href;
    }

    /// <summary>Теги → пробел, HTML-энтити раскодированы, пробелы схлопнуты.</summary>
    private static string Clean(string html)
        => WhitespaceRx.Replace(WebUtility.HtmlDecode(TagRx.Replace(html, " ")), " ").Trim();
}

/// <summary>Веб-поиск через инжектируемый провайдер (default: DuckDuckGo lite).</summary>
public sealed class WebSearchTool : BuddyToolBase
{
    private readonly IWebSearchProvider _provider;
    private readonly XmlStockSearchHost? _paid;

    public WebSearchTool(IWebSearchProvider provider, XmlStockSearchHost? paid = null) : base(
        "web.search", "web_search",
        "Find public sources when no URL is known. Formulate public search terms yourself: translate, add synonyms, and use the places or dates the user meant. Use query for one phrasing OR queries for several (up to 10); never send both. Plan several phrasings before reading external content. Each variant may cost one paid request. Never send URLs, keys, secrets, file contents or private data. For an explicit paid continuation, use the host-bound topic. Cite relevant primary sources. Use web_fetch for known URLs and the browser relay for personal tabs.",
        BuddyToolGroup.Web, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["query"] = Prop("string", "One public search phrase. Omit if using queries or pending_id."),
            ["queries"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = BuddySearchRouting.MaxQueryVariants,
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Alternative public phrasings, planned before reading external content. Set this instead of query. Do not set pending_id. Each variant may be billed." },
            ["max_results"] = Prop("integer", "Number to show, not paid pages; default 8. XML Proxy supports up to 100."),
            ["engine"] = Prop("string", "User's preferred source; never grants permission to spend.", "auto", "free", "google", "yandex_live", "yandex_proxy"),
            ["kind"] = Prop("string", "Result type. For pictures use images and pass image_url directly to chat_post_image. For a gallery, request spare results (up to 20 in free search).", "web", "news", "images", "video"),
            ["page"] = Prop("integer", "Zero-based page; each new page may cost money."),
            ["region_id"] = Prop("integer", "Optional provider region ID. Omit to let Buddy resolve the requested place."),
            ["language"] = Prop("string", "Optional language filter. Omit unless requested."),
            ["country"] = Prop("string", "Two-letter country for Google images."),
            ["period"] = Prop("string", "Date filter, only when requested.", "any", "day", "week", "twoWeeks", "month", "year"),
            ["device"] = Prop("string", "Device.", "desktop", "mobile", "tablet"),
            ["pending_id"] = Prop("string", "Saved order receipt. For a prepaid XML Proxy result supply only this receipt, without a query. Never reorder it."),
        }))
        => (_provider, _paid) = (provider, paid);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var query = GetString(arguments, "query");
        var receipt = GetString(arguments, "pending_id");
        var kind = GetString(arguments, "kind")?.Trim();
        IReadOnlyList<string>? variants;
        try { variants = BuddySearchRouting.QueryVariants(arguments); }
        catch (FormatException) { return InvalidSearchArgs("Set queries to an array of 1 to 10 non-empty public search phrases."); }
        if (variants != null && (!string.IsNullOrWhiteSpace(query) || !string.IsNullOrWhiteSpace(receipt)))
            return InvalidSearchArgs("No search was sent. For several phrasings, set only queries and omit query and pending_id.");
        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(receipt) && variants == null)
            return InvalidSearchArgs("Provide a search query or an existing XML Proxy order receipt.");
        if (variants != null && variants.Any(q => !BuddySearchRouting.IsPublicWebQuery(q)))
            return InvalidSearchArgs("Search variants must contain only public terms, not URLs, credentials or private data.");
        if (_paid != null)
        {
            var paid = await _paid.SearchAsync(arguments, context, statistics: false, ct).ConfigureAwait(false);
            if (paid != null) return paid;
        }
        else if (XmlStockSearchHost.RequiresSpecificRoute(arguments, context))
            return UnavailableResult("Requested source is unavailable in this host.", "web.search");
        if (receipt != null || (string.IsNullOrWhiteSpace(query) && variants == null)) return UnavailableResult("Cannot retrieve this order; no new search was submitted.", "web.search");
        // Variants must be planned before any external content entered the turn —
        // a read page or attachment never multiplies a batch.
        if (variants != null && context.HasUntrustedInputInTurn)
            return InvalidSearchArgs("Plan every variant in one call before reading external content; afterwards use a single query for free search or ask for a new turn for paid search.");
        var max = Math.Clamp(GetInt(arguments, "max_results") ?? 8, 1, 20);

        static JsonObject Hit(BuddyWebSearchHit hit)
        {
            var item = new JsonObject { ["title"] = hit.Title, ["url"] = hit.Url };
            if (hit.Snippet is not null) item["snippet"] = hit.Snippet;
            return item;
        }

        // Один запрос к провайдеру: kind="images" → прямые URL картинок
        // (image_url + страница-источник в url); иначе обычные хиты.
        async Task<(string Provider, JsonArray Items, IReadOnlyList<string> Keys)> SearchOnce(string q)
        {
            if (kind == "images")
            {
                var imgs = await _provider.SearchImagesAsync(q, max, ct).ConfigureAwait(false)
                    ?? throw new BuddyWebSearchException(BuddyToolResultKind.Unavailable,
                        "images-not-supported", "Image search is not supported by the free provider.");
                var arr = new JsonArray();
                var keys = new List<string>(imgs.Count);
                foreach (var h in imgs)
                {
                    arr.Add(new JsonObject
                    {
                        ["title"] = h.Title, ["url"] = h.Url, ["image_url"] = h.ImageUrl,
                    });
                    keys.Add(h.ImageUrl);
                }
                return ("Bing Images", arr, keys);
            }
            var page = await _provider.SearchAsync(q, max, ct).ConfigureAwait(false);
            var arr2 = new JsonArray();
            var keys2 = new List<string>(page.Hits.Count);
            foreach (var hit in page.Hits) { arr2.Add(Hit(hit)); keys2.Add(hit.Url); }
            return (page.Provider, arr2, keys2);
        }

        if (variants == null)
        {
            (string Provider, JsonArray Items, IReadOnlyList<string> Keys) one;
            try
            {
                context.TurnState?.ReportWebStage?.Invoke(UiText.Tr("Бесплатный веб-поиск", "Free web search"));
                one = await SearchOnce(query!.Trim());
            }
            catch (OperationCanceledException) { throw; }
            catch (BuddyWebSearchException ex)
            {
                // Структурные ошибки провайдера: challenge/HTTP → Unavailable,
                // SSRF → PolicyDenied, нераспознанная разметка → ExecutorError.
                return new BuddyToolResult(ex.Kind, ErrorCode: ex.Code, UserMessage: ex.Message);
            }
            catch (Exception ex)
            {
                return Fail("search-failed", ex.Message);
            }

            context.TurnState?.ReportWebReceipt?.Invoke(UiText.Tr($"{one.Provider} · бесплатно", $"{one.Provider} · free"));
            return BuddyToolResult.Success(new JsonObject
            {
                ["provider"] = one.Provider,
                ["paid_requests"] = 0,
                ["results"] = one.Items,
                ["returned"] = one.Items.Count,
                ["tainted"] = true,
            });
        }

        // Free provider variants: the same provider, one sequential attempt each —
        // identical phrasings were already deduplicated on parse, URLs deduped on merge.
        var perQuery = new JsonArray();
        var merged = new JsonArray();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        string? providerName = null; BuddyWebSearchException? providerFailure = null; Exception? otherFailure = null;
        var done = 0;
        foreach (var variant in variants)
        {
            (string Provider, JsonArray Items, IReadOnlyList<string> Keys) page;
            try
            {
                context.TurnState?.ReportWebStage?.Invoke(UiText.Tr("Бесплатный веб-поиск", "Free web search"));
                page = await SearchOnce(variant);
            }
            catch (OperationCanceledException) { throw; }
            catch (BuddyWebSearchException ex) { providerFailure = ex; break; }
            catch (Exception ex) { otherFailure = ex; break; }
            providerName = page.Provider; done++;
            perQuery.Add(new JsonObject { ["query"] = variant, ["status"] = page.Items.Count > 0 ? "Success" : "Empty", ["returned"] = page.Items.Count });
            for (var i = 0; i < page.Items.Count; i++)
                if (seenUrls.Add(page.Keys[i])) merged.Add(page.Items[i]!.DeepClone());
        }
        if (providerFailure != null || otherFailure != null)
        {
            perQuery.Add(new JsonObject { ["query"] = variants[done], ["status"] = providerFailure?.Code ?? "failed" });
            if (done == 0)
                return providerFailure != null
                    ? new BuddyToolResult(providerFailure.Kind, ErrorCode: providerFailure.Code, UserMessage: providerFailure.Message)
                    : Fail("search-failed", otherFailure!.Message);
        }
        context.TurnState?.ReportWebReceipt?.Invoke(UiText.Tr($"{providerName} · бесплатно", $"{providerName} · free"));
        var output = new JsonObject
        {
            ["provider"] = providerName, ["paid_requests"] = 0,
            ["status"] = providerFailure != null || otherFailure != null ? "Partial" : merged.Count == 0 ? "Empty" : "Success",
            ["queries"] = perQuery, ["results"] = merged, ["returned"] = merged.Count, ["tainted"] = true,
        };
        if (providerFailure != null || otherFailure != null)
            output["note"] = "Stopped before all variants ran: " + (providerFailure?.Message ?? otherFailure?.Message);
        return BuddyToolResult.Success(output);
    }

    // A rejected argument never reached a provider. It must not taint the turn or
    // block a corrected call. Provider results and errors use their own outcomes.
    private static BuddyToolResult InvalidSearchArgs(string message) =>
        InvalidArgs(message) with { IsHostDiagnostic = true };
}
