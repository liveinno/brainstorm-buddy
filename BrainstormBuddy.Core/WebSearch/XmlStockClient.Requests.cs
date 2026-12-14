using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BrainstormBuddy.Tools.Impl;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockClient
{
    private const int MaxXmlResults = 100;
    private const int MaxStatRows = 2000;
    private const int MaxUrlLength = 4096;
    private const int DefaultProxyGroupBy = 10;
    private const int DefaultWordstatGroupBy = 50;

    public static XmlStockValidationError? ValidateRequest(XmlStockRequest request)
        => ValidateRequest(request, DateOnly.FromDateTime(DateTime.UtcNow), false);

    private static XmlStockValidationError? ValidateRequest(XmlStockRequest request, DateOnly today, bool delayedPoll)
    {
        if (!Enum.IsDefined(request.Service)) return XmlStockValidationError.InvalidService;
        if (!Enum.IsDefined(request.Kind) || (request.Service, request.Kind) is
            (XmlStockService.YandexLive, XmlStockSearchKind.News) or
            (XmlStockService.YandexProxy or XmlStockService.Wordstat, not XmlStockSearchKind.Web))
            return XmlStockValidationError.UnsupportedKind;

        var wordstat = request.Service == XmlStockService.Wordstat;
        if (request.MaxResults < 1 || request.MaxResults > (wordstat ? MaxStatRows : MaxXmlResults))
            return XmlStockValidationError.InvalidLimit;
        if (request.Page < 0 || (wordstat || (request.Service, request.Kind) == (XmlStockService.Google, XmlStockSearchKind.Images)) && request.Page != 0)
            return XmlStockValidationError.InvalidPage;
        if (request.RegionId is <= 0 || (request.Service, request.Kind) == (XmlStockService.Google, XmlStockSearchKind.Images) && request.RegionId.HasValue)
            return XmlStockValidationError.InvalidRegion;
        if (request.AiOverview && (request.Service, request.Kind) != (XmlStockService.Google, XmlStockSearchKind.Web) ||
            request.Turbo && (request.Service, request.Kind) != (XmlStockService.YandexLive, XmlStockSearchKind.Web) ||
            request.Delayed && request.Service != XmlStockService.YandexProxy)
            return XmlStockValidationError.UnsupportedMode;
        if (request.Device is { } device && (!Enum.IsDefined(device) || !wordstat && device == XmlStockDevice.All ||
            request.Service is XmlStockService.Google or XmlStockService.YandexLive && device == XmlStockDevice.Tablet))
            return XmlStockValidationError.InvalidDevice;
        if (request.Country is { } country && (request.Service != XmlStockService.Google ||
            country.Length != 2 || !country.All(char.IsAsciiLetter)))
            return XmlStockValidationError.InvalidCountry;
        if (request.Language is { } language && !(request.Service switch
            {
                XmlStockService.Google => IsLanguageTag(language),
                XmlStockService.YandexLive => language is "ru" or "en" or "be" or "id" or "kk" or "de" or "tt" or "tr" or "uk" or "fr",
                _ => false
            }))
            return XmlStockValidationError.InvalidLanguage;
        if (request.SafeSearch.HasValue && request.Service is not (XmlStockService.Google or XmlStockService.YandexProxy) ||
            request.ProxyFilter is { } filter && (!Enum.IsDefined(filter) || request.Service != XmlStockService.YandexProxy) ||
            request.ProxySort is { } sort && (!Enum.IsDefined(sort) || request.Service != XmlStockService.YandexProxy) ||
            request.SafeSearch is { } safe && request.ProxyFilter is { } explicitFilter &&
                explicitFilter != (safe ? XmlStockProxyFilter.Strict : XmlStockProxyFilter.None))
            return XmlStockValidationError.InvalidFilter;

        if (request.GroupBy is { } groupBy && !(request.Service switch
            {
                XmlStockService.YandexProxy => groupBy is >= 10 and <= 100 && groupBy % 10 == 0,
                XmlStockService.Wordstat => request.WordstatMethod == XmlStockWordstatMethod.Words && groupBy is >= 1 and <= 2000,
                _ => false
            }))
            return XmlStockValidationError.InvalidGroupBy;
        // XML Proxy rejects pages that would contain hits beyond position 250.
        if (request.Service == XmlStockService.YandexProxy && (request.Page + 1L) * (request.GroupBy ?? DefaultProxyGroupBy) > 250)
            return XmlStockValidationError.InvalidPage;

        if (request.PublicImageUrl is { } imageUrl)
        {
            if ((request.Service, request.Kind) != (XmlStockService.YandexLive, XmlStockSearchKind.Images) ||
                !string.IsNullOrWhiteSpace(request.Query) || ParsePublicUrl(imageUrl) is not { } image ||
                !image.IsDefaultPort || image.Fragment.Length != 0 || HasAuthenticationQuery(image))
                return XmlStockValidationError.InvalidImageUrl;
        }
        else if (!delayedPoll && !(wordstat && request.WordstatMethod == XmlStockWordstatMethod.RegionsTree) &&
            (!IsValidSearchText(request.Query, request.Service) || request.Service == XmlStockService.YandexLive &&
                request.Query.Contains("image:", StringComparison.OrdinalIgnoreCase)))
            return XmlStockValidationError.InvalidQuery;

        if (wordstat) return ValidateWordstat(request, today);

        if (request.WordstatMethod != XmlStockWordstatMethod.Words || request.WordstatPeriod.HasValue ||
            !request.WordstatRegions.IsDefaultOrEmpty || request.WordstatRegionType.HasValue)
            return XmlStockValidationError.UnsupportedMode;
        if (request.SearchPeriod == XmlStockSearchPeriod.Custom)
        {
            if (request.Service != XmlStockService.Google || request.Start is not { } start || request.End is not { } end || start > end)
                return XmlStockValidationError.InvalidPeriod;
        }
        else if (request.Start.HasValue || request.End.HasValue || !(request.Service switch
            {
                XmlStockService.Google => request.SearchPeriod is XmlStockSearchPeriod.Any or XmlStockSearchPeriod.Day or
                    XmlStockSearchPeriod.Week or XmlStockSearchPeriod.Month or XmlStockSearchPeriod.Year,
                XmlStockService.YandexLive => request.SearchPeriod is XmlStockSearchPeriod.Any or XmlStockSearchPeriod.Day or
                    XmlStockSearchPeriod.TwoWeeks or XmlStockSearchPeriod.Month,
                _ => request.SearchPeriod == XmlStockSearchPeriod.Any
            }))
            return XmlStockValidationError.InvalidPeriod;
        return null;
    }

    private static XmlStockValidationError? ValidateWordstat(XmlStockRequest request, DateOnly today)
    {
        if (!Enum.IsDefined(request.WordstatMethod)) return XmlStockValidationError.UnsupportedMode;
        var acceptsRegions = request.WordstatMethod is XmlStockWordstatMethod.Words or XmlStockWordstatMethod.History;
        if ((!acceptsRegions || !request.WordstatRegions.IsDefaultOrEmpty) && request.RegionId.HasValue ||
            !request.WordstatRegions.IsDefaultOrEmpty && (!acceptsRegions || request.WordstatRegions.Length > 100 ||
                request.WordstatRegions.Any(id => id is 0 or int.MinValue)))
            return XmlStockValidationError.InvalidRegion;
        if (request.WordstatRegionType is { } type &&
            (request.WordstatMethod != XmlStockWordstatMethod.Regions || !Enum.IsDefined(type)))
            return XmlStockValidationError.InvalidRegion;
        if (request.WordstatMethod == XmlStockWordstatMethod.RegionsTree)
        {
            if (!string.IsNullOrWhiteSpace(request.Query)) return XmlStockValidationError.InvalidQuery;
            if (request.Device.HasValue) return XmlStockValidationError.InvalidDevice;
        }
        if (request.SearchPeriod != XmlStockSearchPeriod.Any) return XmlStockValidationError.InvalidPeriod;
        if (request.WordstatMethod != XmlStockWordstatMethod.History)
            return request.WordstatPeriod.HasValue || request.Start.HasValue || request.End.HasValue
                ? XmlStockValidationError.InvalidPeriod : null;

        if (request.Start is not { } start || request.End is not { } end || start > end ||
            start < new DateOnly(2018, 1, 1) || end > today)
            return XmlStockValidationError.InvalidPeriod;
        return (request.WordstatPeriod switch
        {
            XmlStockWordstatPeriod.Day => today.DayNumber - start.DayNumber <= 60 && end.DayNumber - start.DayNumber < 60,
            XmlStockWordstatPeriod.Week => start.DayOfWeek == DayOfWeek.Monday && end.DayOfWeek == DayOfWeek.Sunday,
            XmlStockWordstatPeriod.Month => start.Day == 1 && end.Day == DateTime.DaysInMonth(end.Year, end.Month),
            _ => false
        }) ? null : XmlStockValidationError.InvalidPeriod;
    }

    private static bool IsValidSearchText(string? text, XmlStockService service)
    {
        var limitWords = service is XmlStockService.YandexProxy or XmlStockService.Wordstat;
        if (string.IsNullOrWhiteSpace(text) || text.Length > (limitWords ? 400 : 2048)) return false;
        var inWord = false;
        var words = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsControl(c)) return false;
            if (char.IsSurrogate(c))
            {
                if (!char.IsSurrogatePair(text, i)) return false;
                i++;
            }
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord)
            {
                inWord = true;
                if (limitWords && ++words > 40) return false;
            }
        }
        return true;
    }

    private static bool IsLanguageTag(string tag)
    {
        if (tag.Length is < 2 or > 16) return false;
        var dash = tag.IndexOf('-');
        if (dash == -1) return tag.Length <= 3 && tag.All(char.IsAsciiLetter);
        return dash is 2 or 3 && tag[..dash].All(char.IsAsciiLetter) &&
            tag[(dash + 1)..].Split('-').All(part => part.Length is >= 2 and <= 8 && part.All(char.IsAsciiLetterOrDigit));
    }

    private static Uri? ParsePublicUrl(string raw)
    {
        if (raw.Length is 0 or > MaxUrlLength || raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')) return null;
        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0 || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
            return null;
        var authority = raw.AsSpan(schemeEnd + 3);
        var end = authority.IndexOfAny('/', '?', '#');
        if ((end == -1 ? authority : authority[..end]).Contains('@')) return null;
        var host = uri.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
        {
            if (WebFetchGuard.IsBlockedAddress(address)) return null;
        }
        else if (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.') ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
            return null;
        return uri;
    }

    private static async Task<bool> IsPublicImageHostAsync(Uri image, CancellationToken ct)
    {
        if (IPAddress.TryParse(image.IdnHost, out var address)) return !WebFetchGuard.IsBlockedAddress(address);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(image.IdnHost, ct).ConfigureAwait(false);
            return addresses.Length > 0 && !addresses.Any(WebFetchGuard.IsBlockedAddress);
        }
        catch (SocketException) { return false; }
    }

    private static bool HasAuthenticationQuery(Uri uri)
    {
        var query = uri.Query.AsSpan();
        if (query.IsEmpty) return false;
        query = query[1..];
        while (!query.IsEmpty)
        {
            var end = query.IndexOfAny('&', ';');
            var pair = end < 0 ? query : query[..end];
            query = end < 0 ? default : query[(end + 1)..];
            var equal = pair.IndexOf('=');
            var name = XmlStockCredentials.DecodeQueryComponent(equal < 0 ? pair : pair[..equal]);
            if (name is not null && (name.Equals("user", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("key", StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    private static string ServicePath(XmlStockService service) => service switch
    {
        XmlStockService.Google => "/google/xml/",
        XmlStockService.YandexLive => "/yandexlive/xml/",
        XmlStockService.YandexProxy => "/yandex/xml/",
        XmlStockService.Wordstat => "/wordstat/json/",
        _ => throw new InvalidOperationException("Unknown XMLStock service.")
    };

    private static string BuildTarget(XmlStockRequest request, XmlStockCredentials credentials, XmlStockPending? pending)
    {
        var target = new StringBuilder(ServicePath(request.Service));
        target.Append("?user=").Append(Uri.EscapeDataString(credentials.User));
        Add("key", credentials.Key);
        if (pending?.Kind == XmlStockQueueKind.ProxyDelayed)
        {
            Add("req_id", pending.RequestId!);
            return target.ToString();
        }

        if (request.Service == XmlStockService.Wordstat)
        {
            Add("pagetype", request.WordstatMethod == XmlStockWordstatMethod.RegionsTree ? "regionsTree" : Lower(request.WordstatMethod));
            if (request.WordstatMethod != XmlStockWordstatMethod.RegionsTree)
            {
                Add("query", request.Query);
                Add("device", Lower(request.Device ?? XmlStockDevice.All));
            }
            if (request.WordstatMethod is XmlStockWordstatMethod.Words or XmlStockWordstatMethod.History)
                Add("regions", request.WordstatRegions.IsDefaultOrEmpty
                    ? request.RegionId?.ToString(CultureInfo.InvariantCulture) ?? "all"
                    : string.Join(',', request.WordstatRegions.Select(n => n.ToString(CultureInfo.InvariantCulture))));
            switch (request.WordstatMethod)
            {
                case XmlStockWordstatMethod.Words:
                    AddNumber("groupby", request.GroupBy ?? DefaultWordstatGroupBy);
                    break;
                case XmlStockWordstatMethod.History:
                    Add("period", Lower(request.WordstatPeriod!.Value));
                    Add("start", request.Start!.Value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));
                    Add("end", request.End!.Value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));
                    break;
                case XmlStockWordstatMethod.Regions:
                    Add("distributionby", Lower(request.WordstatRegionType ?? XmlStockWordstatRegionType.All));
                    break;
            }
            return target.ToString();
        }

        Add("query", request.PublicImageUrl is { } image ? "image:" + image : request.Query);
        if ((request.Service, request.Kind) != (XmlStockService.Google, XmlStockSearchKind.Images)) AddNumber("page", request.Page);
        Add("device", Lower(request.Device ?? XmlStockDevice.Desktop));
        if (request.RegionId is { } region) AddNumber("lr", region);
        if (request.Service is XmlStockService.Google or XmlStockService.YandexLive)
        {
            // Both parameter tables mark a PRESENT empty tbm as organic. Omission could inherit Turbo.
            Add("tbm", request.Turbo ? "turbo" : request.Kind == XmlStockSearchKind.Web ? "" : Lower(request.Kind));
            Add("ads", "0");
            Add("related", "0");
            Add("hlword", "0");
        }
        switch (request.Service)
        {
            case XmlStockService.Google:
                Add("ai", request.AiOverview ? "1" : "0");
                Add("safe", request.SafeSearch == false ? "off" : "on");
                if (request.Country is { } country) Add("gl", country.ToLowerInvariant());
                if (request.Language is { } ui) Add("hl", ui);
                Add("tbs", request.SearchPeriod switch
                {
                    XmlStockSearchPeriod.Day => "qdr:d",
                    XmlStockSearchPeriod.Week => "qdr:w",
                    XmlStockSearchPeriod.Month => "qdr:m",
                    XmlStockSearchPeriod.Year => "qdr:y",
                    XmlStockSearchPeriod.Custom => FormattableString.Invariant($"cdr:1,cd_min:{request.Start:M/d/yyyy},cd_max:{request.End:M/d/yyyy}"),
                    _ => ""
                });
                break;
            case XmlStockService.YandexLive:
                Add("scroller", "0");
                if (request.Language is { } content) Add("lang", content);
                if (request.SearchPeriod != XmlStockSearchPeriod.Any)
                    AddNumber("within", request.SearchPeriod switch
                    {
                        XmlStockSearchPeriod.Day => 77, XmlStockSearchPeriod.TwoWeeks => 1, _ => 2
                    });
                break;
            case XmlStockService.YandexProxy:
                // 0 is the hybrid mode; it must not inherit an account's delayed setting.
                Add("delayed", request.Delayed ? "1" : "0");
                AddNumber("groupby", request.GroupBy ?? DefaultProxyGroupBy);
                Add("sortby", request.ProxySort switch
                {
                    XmlStockProxySort.NewestFirst => "tm.order=descending",
                    XmlStockProxySort.OldestFirst => "tm.order=ascending",
                    _ => "rlv"
                });
                Add("filter", Lower(request.ProxyFilter ?? request.SafeSearch switch
                {
                    true => XmlStockProxyFilter.Strict, false => XmlStockProxyFilter.None, _ => XmlStockProxyFilter.Moderate
                }));
                break;
        }
        return target.ToString();

        void Add(string name, string value) => target.Append('&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        void AddNumber(string name, int value) => Add(name, value.ToString(CultureInfo.InvariantCulture));
    }

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
