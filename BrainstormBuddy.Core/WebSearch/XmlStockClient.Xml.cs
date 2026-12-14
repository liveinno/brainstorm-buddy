using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockClient
{
    private const int MaxXmlDepth = 32;
    private const int MaxXmlNodes = 50_000;
    private const int MaxOverviewBytes = 64 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static XmlStockResponse ReadSearch(XmlStockRequest request, XmlStockPending? prior,
        XmlStockResponse result, ArraySegment<byte> body, ResultFilter filter)
    {
        var response = ReadXmlEnvelope(body);
        var errors = response.Elements().Where(node => IsName(node, "error")).Take(2).ToArray();
        var ids = response.Elements().Where(node => IsName(node, "req_id")).Take(2).ToArray();
        var results = Child(response, "results", "grouping") ?? (request.Kind switch
        {
            XmlStockSearchKind.Images => Child(response, "images"),
            XmlStockSearchKind.Video => Child(response, "videos"),
            XmlStockSearchKind.News => Child(response, "news"),
            _ => null
        });
        if (errors.Length != 0)
        {
            if (errors.Length != 1 || ids.Length != 0 || results is not null && OrganicDocuments(results, request.Kind).Any()) throw BadPayload();
            var code = ReadErrorCode(errors[0]);
            if (request.AiOverview && code == 15)
                result = result with { AiCharge = InspectAiCharge(Child(response, "ai")) };
            return SearchError(request, prior, result, code);
        }
        if (ids.Length != 0)
        {
            var id = ids[0].Value.Trim();
            if (ids.Length != 1 || results is not null || request.Service != XmlStockService.YandexProxy ||
                !request.Delayed || !IsRequestId(id) || filter.ContainsCredential(id) ||
                prior is not null && !string.Equals(id, prior.RequestId, StringComparison.Ordinal)) throw BadPayload();
            return QueueResult(result, XmlStockQueueKind.ProxyDelayed, id,
                prior is null ? XmlStockBilling.Billed : XmlStockBilling.NotBilled);
        }
        if (results is null) throw BadPayload();

        var limit = Math.Min(request.MaxResults, (request.Service, request.Kind) switch
        {
            (XmlStockService.Google or XmlStockService.YandexLive, XmlStockSearchKind.Web) => 10,
            (XmlStockService.YandexLive, XmlStockSearchKind.Images) => 30,
            (XmlStockService.YandexLive, XmlStockSearchKind.Video) => 18,
            (XmlStockService.YandexProxy, _) => request.GroupBy ?? DefaultProxyGroupBy,
            _ => MaxXmlResults
        });
        var hits = new List<XmlStockHit>(limit);
        var truncated = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doc in OrganicDocuments(results, request.Kind))
        {
            if (hits.Count == limit) { truncated = true; break; }
            if (ReadHit(doc, request.Kind, filter) is { } hit && seen.Add(hit.Url)) hits.Add(hit);
        }
        var overview = ReadOverview(request, response, filter, out var aiCharge, ref truncated);
        return result with
        {
            Status = hits.Count == 0 && overview is null ? XmlStockStatus.Empty : XmlStockStatus.Success,
            Billing = SuccessBilling(prior),
            Results = hits.AsReadOnly(),
            AiCharge = aiCharge,
            Overview = overview,
            Truncated = truncated || filter.Truncated,
            HasMore = (request.Service, request.Kind) == (XmlStockService.Google, XmlStockSearchKind.Images)
                ? false : ParseFlag(Value(response, "has_more", "hasMore") ?? Value(results, "has_more", "hasMore"))
        };
    }

    private static XElement ReadXmlEnvelope(ArraySegment<byte> body)
    {
        using var input = new MemoryStream(body.Array!, body.Offset, body.Count, writable: false);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxResponseBytes,
            MaxCharactersFromEntities = 1024,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        XElement? root = null, current = null;
        var nodes = 0;
        while (reader.Read())
        {
            if (reader.Depth > MaxXmlDepth || ++nodes > MaxXmlNodes || reader.AttributeCount > 32) throw BadPayload();
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    var node = new XElement(reader.LocalName);
                    // The only attribute required for normalization is the numeric provider error code.
                    if (reader.GetAttribute("code") is { } code) node.SetAttributeValue("code", code);
                    if (current is null) root = node;
                    else current.Add(node);
                    if (!reader.IsEmptyElement) current = node;
                    break;
                case XmlNodeType.EndElement:
                    current = current?.Parent;
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.SignificantWhitespace:
                case XmlNodeType.Whitespace:
                    current?.Add(reader.Value);
                    break;
            }
        }
        if (root is null) throw BadPayload();
        if (IsName(root, "response")) return root;
        if (!(IsName(root, "yandexsearch") || IsName(root, "googlesearch") || IsName(root, "xmlstock"))) throw BadPayload();
        return Child(root, "response") ?? throw BadPayload();
    }

    private static IEnumerable<XElement> OrganicDocuments(XElement parent, XmlStockSearchKind kind)
    {
        foreach (var child in parent.Elements())
        {
            if (IsName(child, "grouping") || IsName(child, "group") || IsName(child, "results") ||
                kind == XmlStockSearchKind.Images && (IsName(child, "images") || IsName(child, "sites")) ||
                kind == XmlStockSearchKind.Video && IsName(child, "videos") || kind == XmlStockSearchKind.News && IsName(child, "news"))
            {
                foreach (var doc in OrganicDocuments(child, kind)) yield return doc;
            }
            else if (IsName(child, "doc") || kind switch
            {
                XmlStockSearchKind.Images => IsName(child, "image") || IsName(child, "item"),
                XmlStockSearchKind.Video => IsName(child, "video") || IsName(child, "item"),
                XmlStockSearchKind.News => IsName(child, "article") || IsName(child, "item"),
                _ => false
            })
                yield return child;
        }
    }

    private static XmlStockHit? ReadHit(XElement doc, XmlStockSearchKind kind, ResultFilter filter)
    {
        if (Value(doc, "contenttype")?.Trim().ToLowerInvariant() is { Length: > 0 } type && type != "organic" &&
            !(kind switch
            {
                XmlStockSearchKind.Web => type == "web",
                XmlStockSearchKind.Images => type is "image" or "images",
                XmlStockSearchKind.Video => type is "video" or "videos",
                XmlStockSearchKind.News => type is "news" or "article",
                _ => false
            })) return null;
        var media = kind is XmlStockSearchKind.Images or XmlStockSearchKind.Video;
        var url = media ? filter.Url(Value(doc, "pageurl", "sourceurl", "pagelink"), pageOnly: true) ??
            filter.Url(Value(doc, "link", "url"), pageOnly: true) : filter.Url(Value(doc, "url", "link"));
        if (url is null) return null;
        var title = filter.Text(Value(doc, "title", "name"), 300);
        var snip = Value(doc, "snippet", "description");
        if (snip is null && Child(doc, "passages") is { } passages)
            snip = string.Join(' ', passages.Elements().Where(node => IsName(node, "passage")).Take(5).Select(node => node.Value));
        snip ??= Value(doc, "passage", "headline");
        var source = filter.Text(Value(doc, "sourcename", "publisher", "domain", "site", "source"), 160);
        var published = Value(doc, "publishedat", "published_at", "pubdate", "published") ??
            (kind is XmlStockSearchKind.News or XmlStockSearchKind.Video ? Value(doc, "date") : null);
        return new XmlStockHit(title, url, filter.Text(snip, 600), kind,
            source.Length == 0 ? null : source, ParsePublishedDate(published));
    }

    private static DateTimeOffset? ParsePublishedDate(string? value)
    {
        if (value is not { Length: >= 15 and <= 40 }) return null;
        // Do not turn a relative timestamp, date without timezone, or modification date into a publication fact.
        if (!(value.EndsWith('Z') || value.EndsWith("GMT", StringComparison.Ordinal) ||
            value.Length > 20 && value[^6] is '+' or '-')) return null;
        return DateTimeOffset.TryParseExact(value,
            ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyyMMdd'T'HHmmssK", "r"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;
    }

    private static XmlStockOverview? ReadOverview(XmlStockRequest request, XElement response, ResultFilter filter,
        out XmlStockAiCharge charge, ref bool truncated)
    {
        charge = XmlStockAiCharge.NotRequested;
        if (!request.AiOverview) return null;
        var ai = Child(response, "ai");
        charge = InspectAiCharge(ai);
        if (charge != XmlStockAiCharge.Present) return null;
        var encoded = Value(ai!, "answer") ?? "";
        var text = "";
        if (encoded.Length > 0)
        {
            if (encoded.Length <= ((MaxOverviewBytes + 2) / 3) * 4 + 4096)
            {
                var bytes = new byte[Math.Min(MaxOverviewBytes, encoded.Length / 4 * 3)];
                if (Convert.TryFromBase64String(encoded, bytes, out var size))
                {
                    try { text = filter.Text(StrictUtf8.GetString(bytes, 0, size), 8_192); }
                    catch (DecoderFallbackException) { truncated = true; }
                }
                else truncated = true;
            }
            else truncated = true;
        }
        var sources = new List<XmlStockOverviewSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = ai!.Elements().Concat(Child(ai, "sources", "items")?.Elements() ?? []);
        foreach (var item in items)
        {
            if (!(IsName(item, "item") || IsName(item, "source")) ||
                filter.Url(Value(item, "url", "link")) is not { } url || !seen.Add(url)) continue;
            if (sources.Count == 12) { truncated = true; break; }
            var title = filter.Text(Value(item, "title", "name"), 300);
            sources.Add(new XmlStockOverviewSource(url, title.Length == 0 ? null : title));
        }
        return new XmlStockOverview("Google AI Overview", text, sources.AsReadOnly());
    }

    private static XmlStockAiCharge InspectAiCharge(XElement? node)
        => node is null ? XmlStockAiCharge.Absent : ParseFlag(Value(node, "present")) switch
        {
            true => XmlStockAiCharge.Present,
            false => XmlStockAiCharge.Absent,
            _ => XmlStockAiCharge.Unknown
        };

    private static int ReadErrorCode(XElement error)
        => int.TryParse((string?)error.Attribute("code") ?? Value(error, "code"), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var code) ? code : throw BadPayload();

    private static bool? ParseFlag(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" => true, "0" or "false" => false, _ => null
    };

    private static XElement? Child(XElement node, string name) => node.Elements().FirstOrDefault(child => IsName(child, name));
    private static XElement? Child(XElement node, string first, string second) => Child(node, first) ?? Child(node, second);
    private static string? Value(XElement node, string name) => Child(node, name)?.Value;
    private static string? Value(XElement node, params string[] names)
    {
        foreach (var name in names)
            if (Value(node, name) is { Length: > 0 } value) return value;
        return null;
    }
    private static bool IsName(XElement node, string name) => node.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
    private static InvalidDataException BadPayload() => new("Unexpected XMLStock response structure.");
}
