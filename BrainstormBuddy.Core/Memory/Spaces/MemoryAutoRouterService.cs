using BrainstormBuddy.Memory.Embeddings;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>Итог «Авто-разложить всю память» / пакетной привязки Global-фактов.</summary>
public sealed record AutoOrganizeResult(
    /// <summary>Сколько фактов получили пространство.</summary>
    int Assigned,
    /// <summary>Сколько фактов осталось Global (слабый сигнал — не насилуем).</summary>
    int Skipped,
    /// <summary>Распределение по пространствам: projectId → count.</summary>
    IReadOnlyDictionary<long, int> PerSpaceCounts);

/// <summary>Решение по одному факту (null — оставить Global).</summary>
public sealed record ItemRouteDecision(long? ProjectId, double Score, string Reason)
{
    public static readonly ItemRouteDecision KeepGlobal = new(null, 0.0, "no-signal");
    public bool IsGlobal => ProjectId is null;
}

/// <summary>
/// Фоновый авто-классификатор фактов (BB-083 §2.2, plan Этап B.1): привязывает
/// новые Global-факты к одной из 6 системных сфер или активному проекту по
/// локальным E5-эмбеддингам + лексическим сигналам SpaceTextScoring —
/// 0 токенов LLM. Изолированные (NDA) пространства никогда не получают
/// факты автоматически.
/// </summary>
public sealed class MemoryAutoRouterService
{
    private const string LogCategory = "Memory";

    /// <summary>Ниже порога факт остаётся Global — лучше без привязки,
    /// чем факт уехал в чужую сферу (plan: confidence ≥ 0.72, берём консервативно
    /// ниже, т.к. у нас лексическая шкала уже откалибрована на 0.75-переключение).</summary>
    internal const double AssignThreshold = 0.55;
    /// <summary>Минимальный отрыв лидера от 2-го — иначе факт общий.</summary>
    internal const double AssignMargin = 0.10;

    private readonly IMemoryStore _store;
    private readonly IMemoryEmbeddingProvider? _embeddings;
    private readonly LoggingService? _log;

    public MemoryAutoRouterService(IMemoryStore store,
        IMemoryEmbeddingProvider? embeddings = null, LoggingService? log = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _embeddings = embeddings;
        _log = log;
    }

    /// <summary>Маршрутизировать один факт: при уверенном матче переводит его в
    /// пространство (ScopeType=Project + ScopeId) и обновляет store. Факт с
    /// уже заданным Project-scope переоценивается; Global с null ProjectId —
    /// остаётся.</summary>
    public async Task<ItemRouteDecision> RouteSingleItemAsync(
        MemoryItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var candidates = EligibleSpaces();
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(item.Content))
            return ItemRouteDecision.KeepGlobal;

        var decision = await DecideAsync(item.Content, candidates, ct).ConfigureAwait(false);
        if (decision.ProjectId is { } pid)
        {
            item.ScopeType = MemoryScopeType.Project;
            item.ScopeId = pid;
            _store.UpdateItem(item);
            await _store.TouchProjectActivityAsync(pid, DateTime.UtcNow, ct)
                        .ConfigureAwait(false);
        }
        return decision;
    }

    /// <summary>Разовый проход по накопленным Global-фактам («Авто-разложить
    /// всю память»): назначает уверенные факты в сферы/проекты, остальные
    /// оставляет Global. Не назначает в IsIsolated пространства.</summary>
    public async Task<AutoOrganizeResult> AutoOrganizeGlobalMemoryAsync(
        int maxItems = 500, CancellationToken ct = default)
    {
        var candidates = EligibleSpaces();
        var counts = new Dictionary<long, int>();
        var assigned = 0;
        var skipped = 0;
        if (candidates.Count == 0 || maxItems <= 0)
            return new AutoOrganizeResult(0, 0, counts);

        var items = _store.ListItems(MemoryScopeType.Global, null,
            MemoryItemStatus.Active, Math.Min(maxItems, 2000));
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(item.Content)) { skipped++; continue; }
            var decision = await DecideAsync(item.Content, candidates, ct).ConfigureAwait(false);
            if (decision.ProjectId is { } pid)
            {
                item.ScopeType = MemoryScopeType.Project;
                item.ScopeId = pid;
                _store.UpdateItem(item);
                counts[pid] = counts.GetValueOrDefault(pid) + 1;
                assigned++;
            }
            else skipped++;
        }
        _log?.Info($"Auto-organize memory: {assigned} assigned, {skipped} skipped " +
                   $"({counts.Count} spaces)", LogCategory);
        return new AutoOrganizeResult(assigned, skipped, counts);
    }

    /// <summary>Кандидаты привязки: сферы + незаархивированные проекты;
    /// NDA-изолированные исключены всегда.</summary>
    private List<MemoryProject> EligibleSpaces() =>
        _store.ListProjects().Where(p => !p.IsIsolated && !p.Archived).ToList();

    /// <summary>Та же весовая шкала, что у Слоя 1 роутера (без бонуса текущего
    /// пространства и файлов — факт короткий): имя/правила/домен/описание +
    /// эмбеддинг описания.</summary>
    private async Task<ItemRouteDecision> DecideAsync(
        string content, List<MemoryProject> candidates, CancellationToken ct)
    {
        var tokens = SpaceTextScoring.InformativeTokens(content);
        float[]? qv = null;
        if (_embeddings?.IsAvailable == true)
        {
            try { qv = await _embeddings.EmbedAsync(content, isQuery: true, ct)
                                       .ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log?.Warn($"Auto-router: embedding failed, lexical-only ({ex.Message})",
                    LogCategory);
            }
        }

        var best = (Project: (MemoryProject?)null, Score: 0.0, Signals: "");
        var secondScore = 0.0;
        foreach (var p in candidates)
        {
            double score = 0.0;
            var signals = new List<string>(4);
            var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);

            var nameHits = SpaceTextScoring.Tokenize(p.Name)
                .Count(nt => tokens.Any(t => SpaceTextScoring.TokenMatches(t, nt)));
            if (nameHits > 0) { score += 0.35 * nameHits; signals.Add("name"); }

            var kwHits = SpaceTextScoring.CountKeywordHits(tokens, rules.Keywords);
            if (kwHits > 0) { score += Math.Min(3, kwHits) * 0.30; signals.Add("rules"); }

            var negHits = SpaceTextScoring.CountKeywordHits(tokens, rules.NegativeKeywords);
            if (negHits > 0) score -= Math.Min(3, negHits) * 0.35;

            var seeds = SpaceTextScoring.DomainSeedsFor(p);
            if (seeds != null)
            {
                var seedHits = SpaceTextScoring.CountKeywordHits(tokens, seeds);
                if (seedHits > 0) { score += Math.Min(4, seedHits) * 0.22; signals.Add("domain"); }
            }

            var descHits = SpaceTextScoring.CountKeywordHits(tokens,
                SpaceTextScoring.InformativeTokens(p.Description));
            if (descHits > 0) { score += Math.Min(2, descHits) * 0.12; signals.Add("desc"); }

            if (qv != null)
            {
                var pv = await EmbedSpaceTextAsync(p, ct).ConfigureAwait(false);
                if (pv is { Length: > 0 })
                {
                    var cos = VectorMath.CosineSimilarity(qv, pv);
                    var mapped = Math.Clamp((cos - 0.72) / (0.95 - 0.72), 0.0, 1.0);
                    if (mapped > 0) { score += mapped * 0.50; signals.Add("emb"); }
                }
            }

            score = Math.Min(score, 1.0);
            if (score > best.Score) { secondScore = best.Score; best = (p, score, string.Join(",", signals)); }
            else if (score > secondScore) secondScore = score;
        }

        if (best.Project == null || best.Score < AssignThreshold
            || best.Score - secondScore < AssignMargin)
            return new ItemRouteDecision(null, best.Score,
                $"below-threshold top={best.Score:F2} margin={best.Score - secondScore:F2}");
        return new ItemRouteDecision(best.Project.Id, best.Score,
            $"matched '{best.Project.Name}' ({best.Signals})");
    }

    // Кэш векторов описаний пространств — один прогон EmbedAsync на карточку
    // за батч, а не на каждый факт (embed дорогой — lazy-load ONNX).
    private readonly Dictionary<long, float[]?> _spaceVecCache = new();
    private bool _spaceVecCacheWarmed;

    private async Task<float[]?> EmbedSpaceTextAsync(MemoryProject p, CancellationToken ct)
    {
        if (_spaceVecCache.TryGetValue(p.Id, out var cached)) return cached;
        if (!_spaceVecCacheWarmed)
        {
            // Холодный батч: одним EmbedBatchAsync на все пространства — модель
            // грузится один раз (важно для LocalE5 lazy-loader).
            _spaceVecCacheWarmed = true;
            var all = EligibleSpaces();
            try
            {
                var texts = all.Select(SpaceText).ToList();
                var vecs = await _embeddings!.EmbedBatchAsync(texts, isQuery: false, ct)
                                           .ConfigureAwait(false);
                for (int i = 0; i < all.Count; i++)
                    _spaceVecCache[all[i].Id] = vecs[i];
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* fallback: ниже одиночный embed */ }
        }
        if (_spaceVecCache.TryGetValue(p.Id, out cached)) return cached;
        try
        {
            var v = await _embeddings!.EmbedAsync(SpaceText(p), isQuery: false, ct)
                                      .ConfigureAwait(false);
            _spaceVecCache[p.Id] = v;
            return v;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { _spaceVecCache[p.Id] = null; return null; }
    }

    private static string SpaceText(MemoryProject p)
    {
        var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);
        var kw = rules.Keywords.Count > 0 ? " " + string.Join(" ", rules.Keywords) : "";
        return $"{p.Name} {p.Description}{kw}".Trim();
    }
}
