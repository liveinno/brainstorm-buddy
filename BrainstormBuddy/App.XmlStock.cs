using System.IO;
using BrainstormBuddy.WebSearch;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy;

internal sealed record OwnerSearchTurn(string Text, long ThreadGeneration, long? SpaceId, string? PreviousTopic);

public partial class App
{
    private readonly XmlStockClient _xmlStockClient = new(WindowsXmlStockProxy.ResolveAsync);
    private XmlStockCredentialStore? _xmlStockCredentials;
    private XmlStockLedger? _xmlStockLedger;
    private XmlStockSearchHost? _xmlStockHost;
    private OwnerSearchTurn? _lastOwnerSearchTurn;

    // Called when the composer accepts a message, including one the user later cancels.
    private void SetComposerSearchInput(QaPair? pair, string text, BuddySearchChoice? choice, bool directText)
    {
        if (pair == null) return;
        pair.SearchChoice = choice ?? new();
        var previous = Volatile.Read(ref _lastOwnerSearchTurn);
        if (!directText || string.IsNullOrWhiteSpace(text) || MeetingJournal?.ThreadGeneration is not { } generation)
        {
            Volatile.Write(ref _lastOwnerSearchTurn, null);
            return;
        }

        var space = ActiveSpaceProjectId;
        var topic = previous?.ThreadGeneration == generation && previous.SpaceId == space ? previous.Text : null;
        pair.OwnerSearchTurn = new(text, generation, space, topic);
        // Only keep one prior text, not a linked list of user turns.
        Volatile.Write(ref _lastOwnerSearchTurn, pair.OwnerSearchTurn with { PreviousTopic = null });
    }

    private OwnerSearchTurn? CurrentComposerSearchInput(QaPair? pair)
    {
        if (pair?.OwnerSearchTurn is not { } input || input.ThreadGeneration != MeetingJournal?.ThreadGeneration)
            return null;
        var space = ActiveSpaceProjectId;
        var last = Volatile.Read(ref _lastOwnerSearchTurn);
        // The space router can move the submitted turn before the LLM starts. Track that
        // move without letting an older request overwrite a newer composer submission.
        if (last is { } && last.ThreadGeneration == input.ThreadGeneration && ReferenceEquals(last.Text, input.Text) && last.SpaceId != space)
            Interlocked.CompareExchange(ref _lastOwnerSearchTurn, last with { SpaceId = space }, last);
        return input.SpaceId == space ? input : input with { PreviousTopic = null };
    }
    private XmlStockCredentialStore XmlStockCredentials => _xmlStockCredentials ??= new(() => AppDataDir);
    private readonly object _xmlStockLedgerLock = new();
    internal XmlStockLedger XmlStockSearchLedger
    {
        get
        {
            lock (_xmlStockLedgerLock)
            {
                // The optional goal envelope can only further restrict an isolated test run. Never a user default.
                var qa = Environment.GetEnvironmentVariable("BUDDY_XMLSTOCK_QA_LEDGER");
                return _xmlStockLedger ??= new(Path.Combine(AppDataDir,"xmlstock-usage.db"), qaBudget:
                    string.IsNullOrWhiteSpace(qa) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BUDDY_DATA_DIR")) ? null : new XmlStockQaBudget(qa));
            }
        }
    }
    private XmlStockSearchHost XmlStockHost => _xmlStockHost ??= new(() => Config.XmlStock, XmlStockCredentials, () => XmlStockSearchLedger, _xmlStockClient);

    private void ConfigureXmlStockSettings(SettingsWindow window) => window.ConfigureXmlStock(XmlStockCredentials, new XmlStockSettingsCallbacks
    {
        PrepareProbe = PrepareSearchProbe, RunProbeAsync = RunSearchProbeAsync, ReadUsage = () => XmlStockSearchLedger.GetQuota(Config.XmlStock.Budget)
    });
    private bool ProbeAllowed(XmlStockService service)
    {
        var id = service == XmlStockService.Wordstat ? "web.keyword_stats" : "web.search";
        if (_toolCatalog == null || _toolPolicyProvider == null || !_toolCatalog.TryGet(id,out var tool) || tool == null) return false;
        var origin = new BuddyToolOrigin(BuddyToolActor.MainLlm);
        var space = SpaceToolPolicy.Parse(ActiveSpaceProject()?.ToolAllowlistJson);
        // The dedicated confirmation in Settings covers Ask for this one exact test, never a Deny.
        return _toolPolicyProvider.Resolve(origin,tool.Descriptor) != BuddyPolicyDecision.Deny &&
               SpaceToolPolicy.Evaluate(space,tool.Descriptor) != SpaceToolDecision.Deny;
    }

    private XmlStockProbePreparation PrepareSearchProbe(XmlStockProbeRequest proposed)
    {
        if (Config.XmlStock.Mode == XmlStockMode.Off) return new(null,XmlStockProbeStatus.Disabled);
        if (!ProbeAllowed(proposed.Service)) return new(null,XmlStockProbeStatus.PolicyDenied);
        if (!XmlStockCredentials.TryGet(proposed.Service,out _,out var account)) return new(null,XmlStockProbeStatus.MissingCredentials);
        var req = new XmlStockRequest(proposed.Service, proposed.Query);
        var price = Config.XmlStock.GetActivePriceCeiling(BuddySearchProbeRate(proposed.Service), DateTimeOffset.UtcNow);
        if (price == null) return new(null, XmlStockProbeStatus.PriceUnavailable);
        if (XmlStockClient.ValidateRequest(req) != null) return new(null,XmlStockProbeStatus.Unsupported);
        var snapshot = XmlStockSearchLedger.GetQuota(Config.XmlStock.Budget);
        if (Config.XmlStock.Budget.TaskRequests == 0 || snapshot.Day.RequestsRemaining < 1 || snapshot.Month.RequestsRemaining < 1 ||
            snapshot.Day.RublesRemaining < price.BaseRubles || snapshot.Month.RublesRemaining < price.BaseRubles || snapshot.Goal is { } goal && (goal.RequestsRemaining < 1 || goal.RublesRemaining < price.BaseRubles))
            return new(null,XmlStockProbeStatus.BudgetExhausted);
        return new(new(proposed,price.BaseRubles,account));
    }
    private static XmlStockRateKind BuddySearchProbeRate(XmlStockService service) => service switch { XmlStockService.Google => XmlStockRateKind.Google, XmlStockService.YandexLive => XmlStockRateKind.YandexLive,
        XmlStockService.YandexProxy => XmlStockRateKind.YandexProxy, _ => XmlStockRateKind.WordstatWords };
    private async Task<XmlStockProbeResult> RunSearchProbeAsync(XmlStockProbePlan plan, CancellationToken ct)
    {
        var p = PrepareSearchProbe(plan.Request);
        if (p.Plan == null) return new(p.Status);
        if (p.Plan.AccountScope != plan.AccountScope || p.Plan.MaximumRubles > plan.MaximumRubles || !XmlStockCredentials.TryGet(plan.Request.Service,out var key,out var revision) || revision != plan.AccountScope) return new(XmlStockProbeStatus.PlanChanged);
        XmlStockSpendPolicy ReadPolicy()
        {
            var cfg = Config.XmlStock;
            var price = cfg.GetActivePriceCeiling(BuddySearchProbeRate(plan.Request.Service), DateTimeOffset.UtcNow);
            var current = XmlStockCredentials.TryGet(plan.Request.Service,out _,out var account);
            return new(cfg.Budget,price,cfg.Mode != XmlStockMode.Off && ProbeAllowed(plan.Request.Service) && price != null && price.BaseRubles <= plan.MaximumRubles && current && account == plan.AccountScope,AccountScope:account);
        }
        var policy = ReadPolicy();
        var ctx = new XmlStockExecutionContext(Guid.NewGuid().ToString("N"),"settings",revision,"settings",policy.Limits,policy.Price) { ForceRefresh = true, StoreResults = false, RefreshPolicy = _ => ValueTask.FromResult(ReadPolicy()) };
        var result = await XmlStockSearchLedger.ExecuteAsync(new(plan.Request.Service,plan.Request.Query),ctx,_xmlStockClient,key,ct).ConfigureAwait(false);
        var status = result.Response?.Status switch { XmlStockStatus.Success => XmlStockProbeStatus.Success, XmlStockStatus.Empty => XmlStockProbeStatus.NoResults, XmlStockStatus.AuthenticationFailed or XmlStockStatus.Forbidden => XmlStockProbeStatus.Unauthorized,
            XmlStockStatus.ProxyUnresolved => XmlStockProbeStatus.ProxyUnresolved,
            _ => result.State switch { XmlStockExecutionState.Pending => XmlStockProbeStatus.Pending, XmlStockExecutionState.Unknown => XmlStockProbeStatus.Uncertain,
                XmlStockExecutionState.Blocked when result.BlockReason == XmlStockBlockReason.PriceUnconfirmed => XmlStockProbeStatus.PriceUnavailable,
                XmlStockExecutionState.Blocked when result.BlockReason is XmlStockBlockReason.DayRequests or XmlStockBlockReason.MonthRequests or XmlStockBlockReason.DayRubles or XmlStockBlockReason.MonthRubles or XmlStockBlockReason.GoalRequests or XmlStockBlockReason.GoalRubles => XmlStockProbeStatus.BudgetExhausted,
                _ => XmlStockProbeStatus.Rejected } };
        return new(status,result.Response?.Returned ?? 0,result.EstimatedCharge);
    }
}
