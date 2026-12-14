using System.Collections.ObjectModel;

namespace BrainstormBuddy.WebSearch;

public enum XmlStockMode { Off, OnRequest, Automatic }

public enum XmlStockRateKind
{
    Google,
    GoogleAiOverview,
    YandexLive,
    YandexLiveTurbo,
    YandexProxy,
    WordstatWords,
    WordstatHistory,
    WordstatRegions,
    WordstatRegionsTree
}

/// <summary>Full, manually confirmed maximum for one call, not the provider balance or a tariff preset.</summary>
public sealed record XmlStockConfirmedRate(decimal MaxRublesPerRequest, DateTimeOffset ConfirmedAt, DateTimeOffset ValidUntil)
{
    public const int MaxValidityDays = 30;

    internal bool IsValid => MaxRublesPerRequest > 0 && XmlStockBudgetLimits.IsSupportedRubles(MaxRublesPerRequest)
        && ConfirmedAt != default && ValidUntil > ConfirmedAt
        && ValidUntil - ConfirmedAt <= TimeSpan.FromDays(MaxValidityDays);
}

/// <summary>Optional defaults. The request validator must still enforce exact service and vertical capabilities.</summary>
public sealed record XmlStockSearchDefaults
{
    public int? GoogleRegionId { get; init; }
    public int? YandexLiveRegionId { get; init; }
    public int? YandexProxyRegionId { get; init; }
    public string? GoogleLanguage { get; init; }
    public string? YandexLiveLanguage { get; init; }
    public string? GoogleImageCountry { get; init; }
    public XmlStockDevice? Device { get; init; }
    public XmlStockSearchPeriod Period { get; init; } = XmlStockSearchPeriod.Any;
    public bool SafeSearch { get; init; }

    internal const int MoscowGoogleRegion = 1011969;
    internal const int MoscowYandexRegion = 213;

    // Keep null as an explicit provider-default selection on existing profiles.
    internal static XmlStockSearchDefaults ForNewProfile { get; } = new()
    {
        GoogleRegionId = MoscowGoogleRegion,
        YandexLiveRegionId = MoscowYandexRegion,
        YandexProxyRegionId = MoscowYandexRegion,
        GoogleLanguage = "ru",
        YandexLiveLanguage = "ru",
        GoogleImageCountry = "ru",
        Device = XmlStockDevice.Desktop
    };

    public int? GetRegionId(XmlStockService service) => service switch
    {
        XmlStockService.Google => GoogleRegionId,
        XmlStockService.YandexLive => YandexLiveRegionId,
        XmlStockService.YandexProxy => YandexProxyRegionId,
        _ => null
    };

    public string? GetLanguage(XmlStockService service) => service switch
    {
        XmlStockService.Google => GoogleLanguage,
        XmlStockService.YandexLive => YandexLiveLanguage,
        _ => null
    };

    internal XmlStockSearchDefaults Normalize() => new()
    {
        GoogleRegionId = GoogleRegionId is > 0 ? GoogleRegionId : null,
        YandexLiveRegionId = YandexLiveRegionId is > 0 ? YandexLiveRegionId : null,
        YandexProxyRegionId = YandexProxyRegionId is > 0 ? YandexProxyRegionId : null,
        SafeSearch = SafeSearch,
        GoogleLanguage = GoogleLanguage?.ToLowerInvariant() is ("en" or "ru" or "de" or "fr" or "es" or "uk") and var google ? google : null,
        YandexLiveLanguage = YandexLiveLanguage?.ToLowerInvariant() is ("ru" or "en" or "be" or "id" or "kk" or "de" or "tt" or "tr" or "uk" or "fr") and var live ? live : null,
        GoogleImageCountry = GoogleImageCountry?.ToLowerInvariant() is { Length: 2 } country &&
            char.IsAsciiLetter(country[0]) && char.IsAsciiLetter(country[1]) ? country : null,
        Device = Device is XmlStockDevice.Desktop or XmlStockDevice.Mobile or XmlStockDevice.Tablet ? Device : null,
        Period = Period is XmlStockSearchPeriod.Day or XmlStockSearchPeriod.Week or XmlStockSearchPeriod.TwoWeeks
            or XmlStockSearchPeriod.Month or XmlStockSearchPeriod.Year ? Period : XmlStockSearchPeriod.Any
    };
}

/// <summary>Exportable preferences only. The profile's credentials live in Windows Credential Manager.</summary>
public sealed record XmlStockSettings
{
    private static readonly IReadOnlyDictionary<string, XmlStockConfirmedRate> EmptyRates =
        new ReadOnlyDictionary<string, XmlStockConfirmedRate>(new Dictionary<string, XmlStockConfirmedRate>());

    public XmlStockMode Mode { get; init; } = XmlStockMode.Off;
    public XmlStockService? PreferredSource { get; init; }
    public bool UseFreeFallback { get; init; }
    public bool AllowGoogleAiOverview { get; init; }
    public bool AllowYandexLiveTurbo { get; init; }
    public XmlStockBudgetLimits Budget { get; init; } = new();
    public XmlStockSearchDefaults Filters { get; init; } = XmlStockSearchDefaults.ForNewProfile;
    // Use stable operation names. Unknown names from a newer profile must not break loading the rest of AppConfig.
    public IReadOnlyDictionary<string, XmlStockConfirmedRate> Rates { get; init; } = EmptyRates;

    public XmlStockConfirmedRate? GetConfirmedRate(XmlStockRateKind kind) =>
        Enum.IsDefined(kind) && Rates?.TryGetValue(kind.ToString(), out var rate) == true && rate is { IsValid: true }
            ? rate : null;

    public XmlStockSettings WithConfirmedRate(XmlStockRateKind kind, XmlStockConfirmedRate? rate)
    {
        if (!Enum.IsDefined(kind) || rate is { IsValid: false })
            throw new ArgumentException("Invalid XMLStock price ceiling.");
        var rates = new Dictionary<string, XmlStockConfirmedRate>(Rates ?? EmptyRates, StringComparer.Ordinal);
        if (rate == null) rates.Remove(kind.ToString());
        else rates[kind.ToString()] = rate;
        return this with { Rates = new ReadOnlyDictionary<string, XmlStockConfirmedRate>(rates) };
    }

    /// <summary>Returns the exact operation's ceiling. The ledger checks that it is current at dispatch.</summary>
    public XmlStockPriceCeiling? GetPriceCeiling(XmlStockRateKind kind)
    {
        if (GetConfirmedRate(kind) is not { } rate) return null;
        // If there is no Google overview, the ledger can release only the surcharge.
        if (kind == XmlStockRateKind.GoogleAiOverview)
        {
            if (GetConfirmedRate(XmlStockRateKind.Google) is not { } standard || rate.MaxRublesPerRequest < standard.MaxRublesPerRequest)
                return null;
            var confirmed = rate.ConfirmedAt > standard.ConfirmedAt ? rate.ConfirmedAt : standard.ConfirmedAt;
            var expires = rate.ValidUntil < standard.ValidUntil ? rate.ValidUntil : standard.ValidUntil;
            return expires <= confirmed ? null : new XmlStockPriceCeiling(standard.MaxRublesPerRequest, confirmed, expires,
                rate.MaxRublesPerRequest - standard.MaxRublesPerRequest);
        }
        return new XmlStockPriceCeiling(rate.MaxRublesPerRequest, rate.ConfirmedAt, rate.ValidUntil);
    }

    // Published basic plan, not an account balance or an inferred optional tariff.
    // https://xmlstock.com/?do=tariffs — verified 2026-12-06, RUB per 1,000 requests.
    private static readonly DateTimeOffset PublishedRateDate = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    public static XmlStockPriceCeiling? GetPublishedBasePrice(XmlStockRateKind kind) => kind switch
    {
        XmlStockRateKind.Google or XmlStockRateKind.YandexLive =>
            new(0.025m, PublishedRateDate, PublishedRateDate.AddDays(XmlStockConfirmedRate.MaxValidityDays)),
        XmlStockRateKind.YandexProxy =>
            new(0.028m, PublishedRateDate, PublishedRateDate.AddDays(XmlStockConfirmedRate.MaxValidityDays)),
        _ => null,
    };

    /// <summary>Effective ceiling at dispatch: a saved override takes precedence. Optional rates still require explicit input.</summary>
    public XmlStockPriceCeiling? GetActivePriceCeiling(XmlStockRateKind kind, DateTimeOffset now)
    {
        var price = GetConfirmedRate(kind) is not null ? GetPriceCeiling(kind) : GetPublishedBasePrice(kind);
        return price?.IsValidAt(now) == true ? price : null;
    }

    public XmlStockSettings Normalize()
    {
        var limits = Budget ?? new XmlStockBudgetLimits(0, 0, 0, 0, 0);
        var rates = new Dictionary<string, XmlStockConfirmedRate>(StringComparer.Ordinal);
        foreach (var kind in Enum.GetValues<XmlStockRateKind>())
            if (GetConfirmedRate(kind) is { } rate)
                rates.Add(kind.ToString(), rate);
        return this with
        {
            Mode = Enum.IsDefined(Mode) ? Mode : XmlStockMode.Off,
            PreferredSource = PreferredSource is XmlStockService.Google or XmlStockService.YandexLive or XmlStockService.YandexProxy
                ? PreferredSource : null,
            Budget = new XmlStockBudgetLimits(
                Math.Max(0, limits.TaskRequests), Math.Max(0, limits.DayRequests), Math.Max(0, limits.MonthRequests),
                XmlStockBudgetLimits.IsSupportedRubles(limits.DayRubles) ? limits.DayRubles : 0,
                XmlStockBudgetLimits.IsSupportedRubles(limits.MonthRubles) ? limits.MonthRubles : 0),
            Filters = (Filters ?? new()).Normalize(),
            Rates = rates.Count == 0 ? EmptyRates : new ReadOnlyDictionary<string, XmlStockConfirmedRate>(rates)
        };
    }
}

// Secret-free seam between the Settings window and the native, shared-budget paid-search host.
public sealed record XmlStockProbeRequest(XmlStockService Service, string Query);
public sealed record XmlStockProbePlan(XmlStockProbeRequest Request, decimal MaximumRubles, string AccountScope);
public sealed record XmlStockProbePreparation(XmlStockProbePlan? Plan, XmlStockProbeStatus Status = XmlStockProbeStatus.Unavailable);
public sealed record XmlStockProbeResult(XmlStockProbeStatus Status, int Results = 0, decimal? EstimatedRubles = null);
public sealed record XmlStockBalance(decimal Rubles, DateTimeOffset AsOf);

public enum XmlStockProbeStatus
{
    Unavailable, Success, NoResults, Pending, Unauthorized, MissingCredentials, PriceUnavailable, BudgetExhausted,
    Disabled, PolicyDenied, Unsupported, Rejected, Uncertain, PlanChanged, ProxyUnresolved
}
