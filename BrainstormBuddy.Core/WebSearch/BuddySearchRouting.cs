using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy.WebSearch;

public enum BuddySearchSource { Auto, Free, Google, YandexLive, YandexProxy, Browser, Wordstat }
public sealed record BuddySearchChoice(BuddySearchSource Source = BuddySearchSource.Auto, XmlStockSearchKind? Kind = null);

internal sealed partial class BuddySearchRouting
{
    internal static bool ReservedApi(Uri url) => url.IdnHost.TrimEnd('.').Equals("xmlstock.com", StringComparison.OrdinalIgnoreCase)
        && (url.AbsolutePath.StartsWith("/google/", StringComparison.OrdinalIgnoreCase) || url.AbsolutePath.StartsWith("/yandex", StringComparison.OrdinalIgnoreCase)
            || url.AbsolutePath.StartsWith("/wordstat/", StringComparison.OrdinalIgnoreCase) || url.Query.Contains("key=", StringComparison.OrdinalIgnoreCase));
    internal static string? Text(JsonElement a, string k) => a.TryGetProperty(k, out var v) ? v.GetString() : null;
    internal static int? Number(JsonElement a, string k) => a.TryGetProperty(k, out var v) ? v.GetInt32() : null;
    private static T? Option<T>(JsonElement a, string k) where T : struct, Enum => Text(a, k) is { } s
        ? s.Length > 0 && char.IsLetter(s[0]) && Enum.TryParse<T>(s, true, out var e) && Enum.IsDefined(e) ? e : throw new FormatException(k) : null;
    private static DateOnly? Date(JsonElement a, string k) => Text(a, k) is { } s
        ? DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    internal static string Intent(BuddyToolTurnState? turn) => (turn?.RoutineId != null ? turn.RoutinePaidSearchIntent : turn?.OwnerUtterance)?.Trim() ?? "";

    // An explicit change of search method can reuse only the previous direct owner's topic.
    internal static bool PaidRequested(string owner) => !NoPayment().IsMatch(owner) && PaidInstruction().IsMatch(owner);
    internal static bool IsPaidFollowUp(string owner) => PaidRequested(owner) && (PaymentOnly().IsMatch(owner) || PaymentCorrection().IsMatch(owner));

    [GeneratedRegex("""
        \b(?:без\s+(?:оплаты|трат|платного\s+поиска)|только\s+бесплатно
          |не\s+(?:платно|плати|трать|оплачивай|ищи|искать|поищи|погугли|используй\s+(?:платн\w*\s+поиск|xmlstock))
          |without\s+(?:paying|paid\s+search)|free\s+only
          |(?:do\s+not|don't)\s+(?:pay|spend|use\s+(?:paid\s+(?:web\s+)?search|xmlstock)))\b
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NoPayment();

    [GeneratedRegex(@"(?:\b(?:ищи|искать|поищи|найди|погугли|проверь|search|look\s+up)\b[^\r\n.!?]{0,140}\b(?:платно|через\s+(?:платн\w*\s+(?:веб[- ]?)?поиск\w*|xmlstock)|using\s+(?:paid\s+(?:web\s+)?search|xmlstock))\b|\b(?:а\s+через|используй|через|use|via)\s+(?:платн\w*\s+(?:веб[- ]?)?поиск\w*|paid\s+(?:web\s+)?search|xmlstock)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaidInstruction();

    [GeneratedRegex(@"\A\s*(?:(?:нет|да|пожалуйста|please|no)[,\s]+)*(?:(?:не\s+бесплатно(?:\s+(?:ищи|искать|поищи))?\s*,?\s*а\s+)?(?:ищи|поищи|найди|погугли|проверь|search(?:\s+again)?|look\s+up|используй|use)?\s*(?:это\s+|заново\s+|again\s+)?(?:платно|через\s+(?:платн\w*\s+(?:веб[- ]?)?поиск\w*|xmlstock)|(?:using\s+)?(?:paid\s+(?:web\s+)?search|xmlstock)))\s*[.!?…]*\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaymentOnly();
    [GeneratedRegex(@"\A[^\r\n.!?…]{0,40}\bне\s+бесплатно(?:\s+(?:ищи|искать|поищи))?\s*,?\s+а\s+через\s+(?:платн\w*\s+(?:веб[- ]?)?поиск\w*|xmlstock)\s*[.!?…]*\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaymentCorrection();

    internal static bool PrivateBrowser(string s) => Regex.IsMatch(s, @"\b(?:my\s+(?:own\s+)?(?:chrome|browser)|мо(?:[её]м|й|ём)\s+(?:chrome|хром\w*|браузер\w*)|личн\w*\s+кабинет\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static bool KnownUrl(string s) => s.Contains("https://", StringComparison.OrdinalIgnoreCase) || s.Contains("http://", StringComparison.OrdinalIgnoreCase);
    internal static BuddySearchSource Named(string owner)
    {
        if (PrivateBrowser(owner)) return BuddySearchSource.Browser;
        if (NoPayment().IsMatch(owner) || Regex.IsMatch(owner, @"(?:бесплатн\w* поиск|free search)", RegexOptions.IgnoreCase)) return BuddySearchSource.Free;
        // Merely mentioning a company (e.g. Google Pixel) is not consent to buy search.
        if (Regex.IsMatch(owner, @"(?:через|в|через поиск|using|on|via|use|search)\s+(?:google|гугл\w*)\b", RegexOptions.IgnoreCase)) return BuddySearchSource.Google;
        if (Regex.IsMatch(owner, @"(?:через|в|using|on|via|use|search)\s+(?:yandex|яндекс\w*)\s+(?:xml|proxy|прокси)", RegexOptions.IgnoreCase)) return BuddySearchSource.YandexProxy;
        if (Regex.IsMatch(owner, @"(?:через|в|using|on|via|use|search)\s+(?:yandex|яндекс\w*)\b", RegexOptions.IgnoreCase)) return BuddySearchSource.YandexLive;
        if (Regex.IsMatch(owner, @"\b(?:wordstat|вордстат\w*)\b", RegexOptions.IgnoreCase)) return BuddySearchSource.Wordstat;
        return BuddySearchSource.Auto;
    }
    internal static bool QueryFromOwner(string query, string owner)
    {
        if (query.Length is 0 or > 512 || owner.Length == 0 || query.Any(char.IsControl) || query.Contains("key=", StringComparison.OrdinalIgnoreCase)) return false;
        // Do not send model-added proper names, file contents or previous turns. Allow reordering,
        // search operators supplied by the owner and common Russian inflection of longer words.
        var words = Tokens().Matches(owner.ToLowerInvariant()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        var terms = Tokens().Matches(query.ToLowerInvariant());
        return terms.Count != 0 && terms.All(m => words.Contains(m.Value) || (m.Value.Length >= 5 && m.Value.All(c => c is >= 'а' and <= 'я') && words.Any(w => w.Length >= 5 && w.StartsWith(m.Value[..Math.Max(4,m.Value.Length-2)], StringComparison.Ordinal))));
    }
    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)] private static partial Regex Tokens();
    internal const int MaxQueryVariants = 10;

    internal static bool IsPublicWebQuery(string query) => query.Length is > 0 and <= 512 &&
        query.Any(char.IsLetterOrDigit) && Routines.RoutinePaidSearchGrant.IsPublicQuery(
            query.Contains('"') ? query.Replace("\"", "", StringComparison.Ordinal) : query);

    /// <summary>
    /// The optional `queries` array: up to <see cref="MaxQueryVariants"/> distinct non-empty
    /// strings, order kept, case-insensitive duplicates dropped. FormatException on bad input.
    /// </summary>
    internal static List<string>? QueryVariants(JsonElement a)
    {
        if (!a.TryGetProperty("queries", out var list) || list.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > MaxQueryVariants) throw new FormatException("queries");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var variants = new List<string>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString()?.Trim() is not { Length: > 0 and <= 512 } q)
                throw new FormatException("queries");
            if (seen.Add(q)) variants.Add(q);
        }
        return variants;
    }

    /// <summary>
    /// Genuine microphone Omni turn: a direct Voice tool call or a Voice→Main
    /// delegation whose TurnState carries host-set mic provenance. Loopback audio
    /// never sets it — it taints the turn instead.
    /// </summary>
    internal static bool MicOwnerTurn(BuddyToolContext ctx) =>
        ctx.TurnState?.OwnerFromMicrophone == true && ctx.Origin is
            { Actor: BuddyToolActor.Voice, ParentActor: null }
            or { Actor: BuddyToolActor.Delegation, ParentActor: BuddyToolActor.Voice };

    /// <summary>Only clean owner input can authorize model-written public search terms.</summary>
    internal static bool TrustsModelQuery(BuddyToolContext ctx) =>
        !ctx.HasUntrustedInputInTurn && ctx.TurnState is { RoutineId: null } turn &&
        (ctx.Origin is { Actor: BuddyToolActor.MainLlm, ParentActor: null, JobId: null } &&
            (ctx.Origin.IsInteractiveMainChat && ctx.Origin.IsDirectOwnerText || turn.OwnerFromPrivateTelegram)
            || MicOwnerTurn(ctx));
    internal static BuddySearchSource Proposed(JsonElement a) => Text(a,"engine") switch { null or "auto" => BuddySearchSource.Auto, "free" => BuddySearchSource.Free, "google" => BuddySearchSource.Google, "yandex_live" => BuddySearchSource.YandexLive, "yandex_proxy" => BuddySearchSource.YandexProxy, _ => throw new FormatException("engine") };
    internal static XmlStockService Select(XmlStockSettings cfg, BuddySearchSource source, string owner) => source switch
    {
        BuddySearchSource.Google => XmlStockService.Google, BuddySearchSource.YandexLive => XmlStockService.YandexLive,
        BuddySearchSource.YandexProxy => XmlStockService.YandexProxy, BuddySearchSource.Wordstat => XmlStockService.Wordstat,
        _ => cfg.PreferredSource ?? (Regex.IsMatch(owner, @"(?:топ|top|до|первые|first)\s*(?:[2-9]\d|100)\b|\b100\s+(?:ссыл|links)", RegexOptions.IgnoreCase) ? XmlStockService.YandexProxy :
             Regex.IsMatch(owner, @"клиник|узи|стоматолог|ресторан|магазин|рядом со мной|clinic|near me|local service", RegexOptions.IgnoreCase) ? XmlStockService.YandexLive : XmlStockService.Google)
    };

    internal static XmlStockService SelectConnected(XmlStockSettings cfg, BuddySearchSource source, string owner,
        Func<XmlStockService, bool> connected)
    {
        var inferred = Select(cfg, source, owner);
        if (source != BuddySearchSource.Auto || cfg.PreferredSource.HasValue || connected(inferred)) return inferred;
        // Only choose an alternative before any network call, when the owner did not name a provider.
        foreach (var candidate in new[] { XmlStockService.Google, XmlStockService.YandexLive, XmlStockService.YandexProxy })
            if (candidate != inferred && connected(candidate)) return candidate;
        return inferred;
    }
    internal static XmlStockRateKind Rate(XmlStockRequest r) => r.Service switch
    {
        XmlStockService.Google => r.AiOverview ? XmlStockRateKind.GoogleAiOverview : XmlStockRateKind.Google,
        XmlStockService.YandexLive => r.Turbo ? XmlStockRateKind.YandexLiveTurbo : XmlStockRateKind.YandexLive,
        XmlStockService.YandexProxy => XmlStockRateKind.YandexProxy,
        _ => r.WordstatMethod switch { XmlStockWordstatMethod.Words => XmlStockRateKind.WordstatWords, XmlStockWordstatMethod.History => XmlStockRateKind.WordstatHistory, XmlStockWordstatMethod.Regions => XmlStockRateKind.WordstatRegions, _ => XmlStockRateKind.WordstatRegionsTree }
    };
    internal static XmlStockRequest Request(XmlStockService service, JsonElement a, BuddySearchChoice choice, XmlStockSettings cfg, string owner)
    {
        var query = Text(a,"query")?.Trim() ?? "";
        var max = Number(a,"max_results") ?? 8;
        if (service == XmlStockService.Wordstat)
            return new(service,query) { MaxResults = max, WordstatMethod = Option<XmlStockWordstatMethod>(a,"method") ?? XmlStockWordstatMethod.Words,
                WordstatPeriod = Option<XmlStockWordstatPeriod>(a,"period"), WordstatRegionType = Option<XmlStockWordstatRegionType>(a,"region_type"),
                WordstatRegions = a.TryGetProperty("regions", out var regs) ? [.. regs.EnumerateArray().Select(r => r.GetInt32())] : [],
                Device = Option<XmlStockDevice>(a,"device"), Start = Date(a,"start"), End = Date(a,"end") };
        var f = cfg.Filters;
        var kind = choice.Kind ?? Option<XmlStockSearchKind>(a,"kind") ?? XmlStockSearchKind.Web;
        var region = Number(a,"region_id") ?? (owner.Contains("москв",StringComparison.OrdinalIgnoreCase) || owner.Contains("Moscow",StringComparison.OrdinalIgnoreCase)
            ? service == XmlStockService.Google ? XmlStockSearchDefaults.MoscowGoogleRegion : XmlStockSearchDefaults.MoscowYandexRegion : f.GetRegionId(service));
        return new(service,query) { Kind = kind, MaxResults = max, Page = Number(a,"page") ?? 0, RegionId = service == XmlStockService.Google && kind == XmlStockSearchKind.Images ? null : region,
            GroupBy = service == XmlStockService.YandexProxy && max is > 0 and <= 100 ? (max+9)/10*10 : null,
            Language = Text(a,"language") ?? f.GetLanguage(service), Country = Text(a,"country") ?? (kind == XmlStockSearchKind.Images && service == XmlStockService.Google ? f.GoogleImageCountry : null),
            Device = Option<XmlStockDevice>(a,"device") ?? f.Device, SearchPeriod = Option<XmlStockSearchPeriod>(a,"period") ?? f.Period,
            SafeSearch = f.SafeSearch ? true : null, AiOverview = cfg.AllowGoogleAiOverview && service == XmlStockService.Google && kind == XmlStockSearchKind.Web && Regex.IsMatch(owner, @"(?:with|include|enable|с|включи|добавь)\s+(?:AI Overview|ИИ[- ]обзор\w*)", RegexOptions.IgnoreCase),
            Turbo = cfg.AllowYandexLiveTurbo && service == XmlStockService.YandexLive && kind == XmlStockSearchKind.Web && Regex.IsMatch(owner, @"(?:with|use|enable|с|включи|используй|в)\s+(?:режим\w*\s+)?(?:turbo|турбо)\b", RegexOptions.IgnoreCase),
            Delayed = service == XmlStockService.YandexProxy };
    }
}
