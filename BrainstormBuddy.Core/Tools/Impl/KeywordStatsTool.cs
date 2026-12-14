using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.WebSearch;

namespace BrainstormBuddy.Tools.Impl;

internal sealed class KeywordStatsTool(XmlStockSearchHost? host) : BuddyToolBase(
    "web.keyword_stats", "keyword_stats", "Get Yandex Wordstat search demand, not sales or websites. Choose words (last 30 days), history, regions, or the region directory. Copy the phrase from the user's request.",
    BuddyToolGroup.Web, BuddyToolRisk.Low,
    Schema(new JsonObject
    {
        ["query"] = Prop("string", "Public phrase; optional only for regionsTree."),
        ["method"] = Prop("string", "Wordstat operation.", "words", "history", "regions", "regionsTree"),
        ["period"] = Prop("string", "History bucket.", "day", "week", "month"),
        ["start"] = Prop("string", "History start, yyyy-MM-dd."),
        ["end"] = Prop("string", "History end, yyyy-MM-dd."),
        ["regions"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } },
        ["region_type"] = Prop("string", "Regional breakdown.", "all", "regions", "cities"),
        ["device"] = Prop("string", "Device filter.", "all", "desktop", "mobile", "tablet"),
        ["max_results"] = Prop("integer", "Maximum rows to show."),
    }, "method")), IBuddySwitchableTool
{
    public bool IsEnabledNow => host?.WordstatEnabled == true;

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement arguments, BuddyToolContext context, CancellationToken ct) =>
        host == null ? UnavailableResult("Wordstat is not connected.", "web.search") :
        await host.SearchAsync(arguments, context, statistics: true, ct).ConfigureAwait(false)
        ?? UnavailableResult("Wordstat requires its own paid-search permission.", "web.search");
}
