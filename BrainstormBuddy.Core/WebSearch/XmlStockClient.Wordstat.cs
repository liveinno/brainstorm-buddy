using System.Globalization;
using System.Text.Json;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockClient
{
    private static XmlStockResponse ReadWordstat(XmlStockRequest request, XmlStockResponse result,
        ArraySegment<byte> body, ResultFilter filter)
    {
        var bytes = body.AsMemory();
        if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        // The provider's error documentation also shows the common XML error envelope.
        // Never treat an XML payload as successful Wordstat data.
        var at = 0;
        while (at < bytes.Length && bytes.Span[at] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') at++;
        if (at < bytes.Length && bytes.Span[at] == (byte)'<')
        {
            var envelope = ReadXmlEnvelope(body);
            var errors = envelope.Elements().Where(child => IsName(child, "error")).Take(2).ToArray();
            if (errors.Length != 1 || Child(envelope, "results", "req_id") is not null) throw BadPayload();
            return ProviderError(XmlStockService.Wordstat, result, ReadErrorCode(errors[0]));
        }
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw BadPayload();
        if (Get(root, "error") is { } error)
        {
            if (Get(root, "results").HasValue || Get(root, "regions").HasValue || Get(root, "totalCount").HasValue)
                throw BadPayload();
            var value = error.ValueKind == JsonValueKind.Object ? Get(error, "code") : Get(root, "code") ?? error;
            return ProviderError(XmlStockService.Wordstat, result, ReadInt(value));
        }

        var rows = new List<XmlStockStatRow>(Math.Min(request.MaxResults, 50));
        long? total = null;
        var truncated = false;
        switch (request.WordstatMethod)
        {
            case XmlStockWordstatMethod.Words:
                var results = Get(root, "results");
                var associations = Get(root, "associations");
                var totalCount = Get(root, "totalCount");
                if (results is null && associations is null && (totalCount is null || ReadCount(totalCount) != 0)) throw BadPayload();
                total = totalCount is null ? 0 : ReadCount(totalCount);
                if (results is { } phrases) ReadRows(phrases, node => ReadPhrase(node, XmlStockStatRowKind.Phrase));
                if (associations is { } related) ReadRows(related, node => ReadPhrase(node, XmlStockStatRowKind.Association));
                break;
            case XmlStockWordstatMethod.History:
                ReadRows(Get(root, "results") ?? throw BadPayload(), node => new XmlStockStatRow(XmlStockStatRowKind.History)
                {
                    Date = ParsePublishedDate(ReadString(Get(node, "date"))) is { } date
                        ? DateOnly.FromDateTime(date.DateTime) : throw BadPayload(),
                    Count = ReadCount(Get(node, "count")),
                    Share = ReadDecimal(Get(node, "share"))
                });
                break;
            case XmlStockWordstatMethod.Regions:
                ReadRows(Get(root, "results") ?? throw BadPayload(), node => new XmlStockStatRow(XmlStockStatRowKind.Region)
                {
                    RegionId = ReadRegionId(Get(node, "region")),
                    Count = ReadCount(Get(node, "count")),
                    Share = ReadDecimal(Get(node, "share")),
                    AffinityIndex = ReadDecimal(Get(node, "affinityIndex"))
                });
                break;
            case XmlStockWordstatMethod.RegionsTree:
                ReadTree(Get(root, "regions") ?? throw BadPayload(), null);
                break;
        }
        IReadOnlyList<int> regions = request.WordstatRegions.IsDefaultOrEmpty
            ? request.RegionId is { } id ? [id] : [] : request.WordstatRegions;
        var phrase = request.WordstatMethod == XmlStockWordstatMethod.RegionsTree ? null : filter.Text(request.Query, 400);
        var statistics = new XmlStockStatistics(request.WordstatMethod, phrase, request.WordstatPeriod,
            request.Start, request.End, regions, total, rows.AsReadOnly());
        return result with
        {
            Status = (rows.Count == 0 && total.GetValueOrDefault() == 0 ||
                request.WordstatMethod == XmlStockWordstatMethod.Words && total == 0 && rows.All(row => row.Count == 0) && !truncated)
                ? XmlStockStatus.Empty : XmlStockStatus.Success,
            Statistics = statistics,
            Truncated = truncated || filter.Truncated,
            HasMore = false
        };

        XmlStockStatRow ReadPhrase(JsonElement node, XmlStockStatRowKind kind) => new(kind)
        {
            Phrase = filter.Text(ReadString(Get(node, "phrase")) ?? throw BadPayload(), 400),
            Count = Get(node, "count") is { } count ? ReadCount(count) : 0
        };

        void ReadRows(JsonElement array, Func<JsonElement, XmlStockStatRow> map)
        {
            if (array.ValueKind != JsonValueKind.Array) throw BadPayload();
            foreach (var entry in array.EnumerateArray())
            {
                if (rows.Count == request.MaxResults) { truncated = true; break; }
                rows.Add(map(entry));
            }
        }

        void ReadTree(JsonElement array, int? parentId)
        {
            if (array.ValueKind != JsonValueKind.Array) throw BadPayload();
            foreach (var entry in array.EnumerateArray())
            {
                if (rows.Count == request.MaxResults) { truncated = true; break; }
                var id = ReadRegionId(Get(entry, "id"));
                rows.Add(new XmlStockStatRow(XmlStockStatRowKind.RegionNode)
                {
                    RegionId = id,
                    ParentRegionId = parentId,
                    Label = filter.Text(ReadString(Get(entry, "label")) ?? throw BadPayload(), 160)
                });
                if (Get(entry, "children") is { } children) ReadTree(children, id);
                if (truncated) break;
            }
        }
    }

    private static JsonElement? Get(JsonElement parent, string property)
    {
        if (parent.ValueKind != JsonValueKind.Object) throw BadPayload();
        JsonElement? value = null;
        foreach (var item in parent.EnumerateObject())
        {
            if (!item.NameEquals(property)) continue;
            if (value.HasValue) throw BadPayload();
            value = item.Value;
        }
        return value;
    }

    private static string? ReadString(JsonElement? value) => value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static int ReadInt(JsonElement? field)
    {
        if (field is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var integer)) return integer;
        if (ReadString(field) is { Length: <= 16 } text && int.TryParse(text, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out integer)) return integer;
        throw BadPayload();
    }

    private static int ReadRegionId(JsonElement? field)
    {
        var value = ReadInt(field);
        return value >= 0 ? value : throw BadPayload();
    }

    private static long ReadCount(JsonElement? field)
    {
        if (field is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var count) && count >= 0) return count;
        if (ReadString(field) is { Length: <= 20 } text && long.TryParse(text, NumberStyles.None,
            CultureInfo.InvariantCulture, out count)) return count;
        throw BadPayload();
    }

    private static decimal? ReadDecimal(JsonElement? field)
    {
        if (field is null) return null;
        if (field is { ValueKind: JsonValueKind.Number } number && number.TryGetDecimal(out var value) && value >= 0) return value;
        if (ReadString(field) is { Length: <= 40 } text && decimal.TryParse(text, NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) && value >= 0) return value;
        throw BadPayload();
    }
}
