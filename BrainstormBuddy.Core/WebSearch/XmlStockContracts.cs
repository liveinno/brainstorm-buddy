using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace BrainstormBuddy.WebSearch;

public enum XmlStockService { Google, YandexLive, YandexProxy, Wordstat }
public enum XmlStockSearchKind { Web, News, Images, Video }
public enum XmlStockDevice { Desktop, Mobile, Tablet, All }
public enum XmlStockSearchPeriod { Any, Day, Week, TwoWeeks, Month, Year, Custom }
public enum XmlStockProxySort { Relevance, NewestFirst, OldestFirst }
public enum XmlStockProxyFilter { Moderate, Strict, None }
public enum XmlStockWordstatMethod { Words, History, Regions, RegionsTree }
public enum XmlStockWordstatPeriod { Day, Week, Month }
public enum XmlStockWordstatRegionType { All, Regions, Cities }

/// <summary>A local-only credential value. Store both fields as secrets; do not use this type in tool arguments.</summary>
public sealed class XmlStockCredentials
{
    internal const string Host = "xmlstock.com";

    private XmlStockCredentials(string user, string key) => (User, Key) = (user, key);

    internal string User { get; }
    internal string Key { get; }

    public static bool TryCreate(string? user, string? key, [NotNullWhen(true)] out XmlStockCredentials? credentials)
    {
        credentials = null;
        if (!IsToken(user, 64) || !IsToken(key, 512)) return false;
        credentials = new XmlStockCredentials(user, key);
        return true;
    }

    /// <summary>Extract only the service, user and key. Never make a request to the pasted URL.</summary>
    public static bool TryImportUrl(string? url, out XmlStockService service,
        [NotNullWhen(true)] out XmlStockCredentials? credentials)
    {
        service = default;
        credentials = null;
        if (url is null or { Length: > 8192 }) return false;
        var text = url.AsSpan().Trim();
        const string scheme = "https://";
        if (!text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var c in text)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '#') return false;

        var location = text[scheme.Length..];
        var slash = location.IndexOf('/');
        var question = location.IndexOf('?');
        if (slash < 0 || question <= slash) return false;
        var authority = location[..slash];
        if (!authority.Equals(Host, StringComparison.OrdinalIgnoreCase) &&
            !authority.Equals(Host + ":443", StringComparison.OrdinalIgnoreCase)) return false;

        XmlStockService? route = location[slash..question] switch
        {
            "/google/xml/" or "/google/json/" or "/google/html/" => XmlStockService.Google,
            "/yandexlive/xml/" or "/yandexlive/json/" or "/yandexlive/html/" => XmlStockService.YandexLive,
            "/yandex/xml/" => XmlStockService.YandexProxy,
            "/wordstat/json/" => XmlStockService.Wordstat,
            _ => null
        };
        if (route is null) return false;

        string? user = null, key = null;
        var parameters = location[(question + 1)..];
        while (!parameters.IsEmpty)
        {
            var end = parameters.IndexOf('&');
            var pair = end < 0 ? parameters : parameters[..end];
            parameters = end < 0 ? default : parameters[(end + 1)..];
            var equal = pair.IndexOf('=');
            var name = DecodeQueryComponent(equal < 0 ? pair : pair[..equal]);
            if (name is not ("user" or "key")) continue;
            if (equal < 0) return false;
            var value = DecodeQueryComponent(pair[(equal + 1)..]);
            if (string.IsNullOrEmpty(value)) return false;
            if (name == "user")
            {
                if (user is not null) return false;
                user = value;
            }
            else
            {
                if (key is not null) return false;
                key = value;
            }
        }

        if (!TryCreate(user, key, out credentials)) return false;
        service = route.Value;
        return true;
    }

    internal static string? DecodeQueryComponent(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '%') continue;
            if (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])) return null;
            i += 2;
        }
        return WebUtility.UrlDecode(value.ToString());
    }

    private static bool IsToken([NotNullWhen(true)] string? value, int limit)
    {
        if (string.IsNullOrEmpty(value) || value.Length > limit) return false;
        foreach (var c in value)
            if (c is < '!' or > '~') return false;
        return true;
    }

    public override string ToString() => "XMLStock credentials (redacted)";
}

/// <summary>One provider operation; MaxResults caps the local payload, not the number of paid pages.</summary>
public sealed record XmlStockRequest(XmlStockService Service, string Query)
{
    public XmlStockSearchKind Kind { get; init; } = XmlStockSearchKind.Web;
    public int Page { get; init; }
    public int MaxResults { get; init; } = 8;
    public int? RegionId { get; init; }
    /// <summary>Google interface language or Yandex Live content language. Not interchangeable.</summary>
    public string? Language { get; init; }
    public string? Country { get; init; }
    public XmlStockDevice? Device { get; init; }
    public XmlStockSearchPeriod SearchPeriod { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
    public bool? SafeSearch { get; init; }
    public int? GroupBy { get; init; }
    public XmlStockProxySort? ProxySort { get; init; }
    public XmlStockProxyFilter? ProxyFilter { get; init; }
    public bool AiOverview { get; init; }
    public bool Turbo { get; init; }
    public bool Delayed { get; init; }
    /// <summary>Set only for a public image URL explicitly selected by the user; never for an attachment.</summary>
    public string? PublicImageUrl { get; init; }
    public XmlStockWordstatMethod WordstatMethod { get; init; }
    public XmlStockWordstatPeriod? WordstatPeriod { get; init; }
    public ImmutableArray<int> WordstatRegions { get; init; } = [];
    public XmlStockWordstatRegionType? WordstatRegionType { get; init; }

    public override string ToString() => $"XMLStock {Service}/{Kind}, page {Page}";
}

public enum XmlStockValidationError
{
    InvalidService, UnsupportedKind, InvalidQuery, InvalidPage, InvalidRegion, InvalidLanguage,
    InvalidCountry, InvalidDevice, InvalidPeriod, InvalidFilter, InvalidGroupBy, UnsupportedMode,
    InvalidImageUrl, InvalidLimit, InvalidContinuation
}

public enum XmlStockStatus
{
    Success, Empty, Pending, InvalidRequest, AuthenticationFailed, Forbidden, InsufficientBalance,
    DailyLimit, Throttled, ProviderUnavailable, ProviderError, InvalidResponse, TransportError,
    Timeout, Cancelled, RedirectBlocked, QueueExpired, ProxyUnresolved
}

/// <summary>Platform proxy evidence for a credential-free endpoint. A null list is unresolved, not empty.</summary>
public sealed record XmlStockSystemProxyConfiguration(IReadOnlyList<Uri>? ProxyUris, bool CanConnectDirectly);

/// <summary>Charge classification for this HTTP operation only, not the account balance.</summary>
public enum XmlStockBilling { NotBilled, Billed, Unknown }
public enum XmlStockAiCharge { NotRequested, Present, Absent, Unknown }
public enum XmlStockQueueKind { ProxyDelayed, ProxyHybrid, LiveTurbo }

/// <summary>Private host continuation. Persist with its exact request and credential scope, never in a tool response.</summary>
public sealed record XmlStockPending(XmlStockQueueKind Kind, string? RequestId,
    TimeSpan MinimumFirstPollDelay, TimeSpan MinimumNextPollDelay, bool PollMayBeBilled)
{
    /// <summary>A hybrid 210 confirmed the first submission was billed.</summary>
    public bool InitialChargeConfirmed { get; init; }

    public override string ToString() => $"XMLStock pending ({Kind})";
}

public sealed record XmlStockHit(string Title, string Url, string Snippet, XmlStockSearchKind Kind,
    string? Source = null, DateTimeOffset? PublishedAt = null);
public sealed record XmlStockOverviewSource(string Url, string? Title);
public sealed record XmlStockOverview(string Attribution, string Text, IReadOnlyList<XmlStockOverviewSource> Sources);

public enum XmlStockStatRowKind { Phrase, Association, History, Region, RegionNode }
public sealed record XmlStockStatRow(XmlStockStatRowKind Kind)
{
    public string? Phrase { get; init; }
    public long? Count { get; init; }
    public DateOnly? Date { get; init; }
    public decimal? Share { get; init; }
    public decimal? AffinityIndex { get; init; }
    public int? RegionId { get; init; }
    public int? ParentRegionId { get; init; }
    public string? Label { get; init; }
}

public sealed record XmlStockStatistics(XmlStockWordstatMethod Method, string? Phrase,
    XmlStockWordstatPeriod? Period, DateOnly? Start, DateOnly? End, IReadOnlyList<int> Regions,
    long? Total, IReadOnlyList<XmlStockStatRow> Rows)
{
    public int? RollingDays => Method is XmlStockWordstatMethod.Words or XmlStockWordstatMethod.Regions ? 30 : null;
}

/// <summary>One sanitized provider outcome. Cache and estimated cost are computed by the caller.</summary>
public sealed record XmlStockResponse
{
    public string Provider => "XMLStock";
    public required XmlStockService Service { get; init; }
    public XmlStockSearchKind Kind { get; init; }
    public int Page { get; init; }
    public int? RegionId { get; init; }
    public DateTimeOffset AsOf { get; init; }
    public required XmlStockStatus Status { get; init; }
    public required XmlStockBilling Billing { get; init; }
    public XmlStockAiCharge AiCharge { get; init; }
    /// <summary>The client entered the HTTP handler. The provider might not have received the request.</summary>
    public bool WasSent { get; init; }
    public int? ProviderCode { get; init; }
    public int? HttpStatus { get; init; }
    public TimeSpan? RetryAfter { get; init; }
    public XmlStockValidationError? ValidationError { get; init; }
    public XmlStockPending? Pending { get; init; }
    public IReadOnlyList<XmlStockHit> Results { get; init; } = [];
    public XmlStockStatistics? Statistics { get; init; }
    public XmlStockOverview? Overview { get; init; }
    public int Returned => Statistics?.Rows.Count ?? Results.Count;
    public bool Truncated { get; init; }
    public bool? HasMore { get; init; }

    public override string ToString() => $"XMLStock {Service}: {Status} ({Billing})";
}
