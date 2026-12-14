using BrainstormBuddy.Memory.Embeddings;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Memory.Spaces;

/// <summary>Решение авто-роутера пространств.</summary>
public enum SpaceRouteAction
{
    /// <summary>Остаться в текущем контексте (включая «Общий чат»).</summary>
    Stay,
    /// <summary>Переключить активный контекст на TargetProjectId.</summary>
    Switch,
    /// <summary>Жёстко не прыгать: подтянуть read-only факты из нескольких
    /// пространств (кросс-доменный вопрос, §2.1).</summary>
    Multi,
}

/// <summary>Результат маршрутизации одной реплики.</summary>
public sealed record SpaceRouteResult(
    SpaceRouteAction Action,
    /// <summary>Целевое пространство при Action==Switch (null при Stay/Multi).</summary>
    long? TargetProjectId,
    /// <summary>Пространства для read-only кросс-поиска при Action==Multi.</summary>
    IReadOnlyList<long>? ProjectIds,
    double Confidence,
    /// <summary>0 — фильтр служебных реплик; 1 — локальный матч; 2 — LLM-роутер.</summary>
    int Layer,
    string Reason)
{
    public static SpaceRouteResult StayResult(int layer, string reason, double confidence = 0.0) =>
        new(SpaceRouteAction.Stay, null, null, confidence, layer, reason);
    public static SpaceRouteResult SwitchResult(long projectId, double confidence, int layer, string reason) =>
        new(SpaceRouteAction.Switch, projectId, null, confidence, layer, reason);
    public static SpaceRouteResult MultiResult(IReadOnlyList<long> ids, double confidence, int layer, string reason) =>
        new(SpaceRouteAction.Multi, null, ids, confidence, layer, reason);
}

/// <summary>
/// Гибридный авто-роутер пространств (BB-083 §2.1): работает ВНЕ контекста
/// основной LLM (не тратит и не засоряет её историю).
/// Слой 0 (0 мс) — пропуск приветствий/подтверждений/мета-реплик без памяти
/// и без холодного старта. Слой 1 (&lt;30 мс, 0 токенов) — локальный матч по
/// E5-эмбеддингам, AutoMatchRulesJson, встроенным доменным семенам 6 сфер,
/// именам людей и файлам WorkspacePath. Слой 2 — короткий LLM-роутер только
/// при неоднозначности, жёсткий таймаут ≤ 3 с, исходы space:&lt;id&gt; /
/// multi:[…] / stay.
/// Жёсткие инварианты: режим "pinned" → всегда Stay; IsIsolated-пространство
/// никогда не выбирается автоматически и из него никогда не выходят
/// автоматически (NDA hard boundary).
/// </summary>
public sealed class SpaceRouterService
{
    private const string LogCategory = "Memory";
    private static readonly TimeSpan LlmTimeout = TimeSpan.FromMilliseconds(3000);
    private const int WorkspaceListingCap = 64;

    /// <summary>Прямой авто-выбор в Слое 1.</summary>
    internal const double SwitchConfidence = 0.75;
    /// <summary>Отрыв лидера от 2-го кандидата для авто-выбора.</summary>
    internal const double SwitchMargin = 0.12;
    /// <summary>Оба кандидата сильны и близки → кросс-доменный Multi.</summary>
    internal const double MultiMinScore = 0.50;
    internal const double MultiMaxMargin = 0.15;
    /// <summary>Гистерезис: бонус текущему пространству, чтобы не дёргаться
    /// на каждое слово (±1–2 сообщения смежной темы не выкидывают).</summary>
    internal const double CurrentSpaceBonus = 0.08;

    /// <summary>Служебные реплики Слоя 0: приветствия, подтверждения, заливчики
    /// и мета-команды — мгновенный Stay без поиска по памяти.</summary>
    private static readonly HashSet<string> MetaUtterances = new(StringComparer.Ordinal)
    {
        "привет", "приветик", "здравствуй", "здравствуйте", "добрый день",
        "доброе утро", "добрый вечер", "доброй ночи", "хай", "hello", "hi",
        "hey", "ок", "окей", "okay", "ok", "понял", "поняла", "понятно",
        "ясно", "да", "ага", "угу", "хорошо", "ладно", "спасибо", "благодарю",
        "thanks", "thank you", "продолжай", "продолжаем", "давай", "дальше",
        "дальше давай", "ну", "ну и", "так", "стоп", "хватит", "пока",
        "до свидания", "готово", "принято", "согласен", "согласна", "верно",
        "точно", "конечно", "yes", "no", "continue", "go on", "привет как дела",
        "как дела", "приветствую", "здорово", "погнали", "что нового",
    };

    private readonly IMemoryStore _store;
    private readonly IMemoryEmbeddingProvider? _embeddings;
    private readonly Func<string, CancellationToken, Task<string?>>? _llmClassify;
    private readonly LoggingService? _log;

    // Кэш векторов пространств: пересчитывается при смене списка проектов
    // или embedding-тега провайдера (другой базис векторов не смешиваем).
    private readonly object _vecLock = new();
    private readonly Dictionary<long, float[]> _spaceVecs = new();
    private string? _spaceVecTag;
    private long _spaceVecStamp = -1;

    public SpaceRouterService(
        IMemoryStore store,
        IMemoryEmbeddingProvider? embeddings = null,
        Func<string, CancellationToken, Task<string?>>? llmClassify = null,
        LoggingService? log = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _embeddings = embeddings;
        _llmClassify = llmClassify;
        _log = log;
    }

    /// <summary>Инвалидация кэша векторов пространств после мутаций карточек
    /// (Playbook/Description/AutoMatchRules изменились — домен векторов устарел).</summary>
    public void InvalidateSpaceVectorCache()
    {
        lock (_vecLock) { _spaceVecs.Clear(); _spaceVecStamp = -1; }
    }

    /// <summary>
    /// Маршрутизировать очередную реплику пользователя.
    /// <paramref name="currentProjectId"/> — активное пространство
    /// (null = «Общий чат»); <paramref name="spaceRoutingMode"/> —
    /// "auto" | "pinned" из MemoryMeeting.SpaceRoutingMode.
    /// </summary>
    public async Task<SpaceRouteResult> RouteAsync(
        string userUtterance,
        long? currentProjectId,
        string spaceRoutingMode = "auto",
        CancellationToken ct = default)
    {
        // Канальная метка ручного вопроса («[secret] привет») не несёт темы —
        // снимаем её ДО классификации: иначе слово «secret» делает служебное
        // приветствие «содержательным» и слой 0 его пропускает. Снимаем ТОЛЬКО
        // известную метку в начале — «[screen] …», «как дела у Анны?» и прочий
        // контент проходят без усечения.
        userUtterance = StripChannelLabel(userUtterance);

        // ---------------- Слой 0 (0 мс) ----------------
        if (IsMetaUtterance(userUtterance))
            return SpaceRouteResult.StayResult(0, "meta-utterance");

        // ---------------- Жёсткие инварианты ----------------
        if (string.Equals(spaceRoutingMode, "pinned", StringComparison.OrdinalIgnoreCase))
            return SpaceRouteResult.StayResult(0, "pinned-mode");

        var projects = _store.ListProjects();
        MemoryProject? current = currentProjectId.HasValue
            ? projects.FirstOrDefault(p => p.Id == currentProjectId.Value)
            : null;

        // NDA hard boundary: изолированное пространство никогда не покидаем
        // автоматически (даже если тема ушла) — факты не должны вытекать.
        if (current?.IsIsolated == true)
            return SpaceRouteResult.StayResult(0, "isolated-space");

        // Изолированные и архивные пространства — вне кандидатов Слоя 1/2.
        var eligible = projects.Where(p => !p.IsIsolated && !p.Archived).ToList();
        if (eligible.Count == 0)
            return SpaceRouteResult.StayResult(1, "no-candidates");

        var people = _store.ListPeople();
        var scores = await ScoreCandidatesAsync(userUtterance, eligible, people,
                                                current?.Id, ct).ConfigureAwait(false);
        if (scores.Count == 0)
        {
            // Ни одного лексического сигнала — смысл всё равно может быть очевиден
            // («gap in our cash flow» → Финансы). Слой 1 молчит, но это НЕ мета —
            // отдаём реплику Слою 2 (LLM по смыслу, без словарных паттернов).
            if (_llmClassify != null)
            {
                var direct = await RouteWithLlmAsync(userUtterance, eligible, scores,
                                                     current, ct).ConfigureAwait(false);
                if (direct != null) return direct;
            }
            return SpaceRouteResult.StayResult(1, "no-candidates");
        }

        scores.Sort((a, b) => b.Score != a.Score
            ? b.Score.CompareTo(a.Score) : a.Project.Id.CompareTo(b.Project.Id));
        var top = scores[0];
        var second = scores.Count > 1 ? scores[1] : null;
        var secondScore = second?.Score ?? 0.0;
        var margin = top.Score - secondScore;

        // Кросс-доменный вопрос: два пространства сильны и близки
        // («сколько денег ушло на анализы» → Финансы + Здоровье).
        // Конкурирующие сигналы — это как раз случай для классификатора:
        // Слой 2 (LLM по смыслу реплики) может развести домены и выбрать одно
        // пространство; ответ multi:/молчание — сохраняем cross-domain Multi.
        if (top.Score >= MultiMinScore && secondScore >= MultiMinScore
            && margin <= MultiMaxMargin && second != null)
        {
            if (_llmClassify != null)
            {
                var disambig = await RouteWithLlmAsync(userUtterance, eligible,
                    scores, current, ct).ConfigureAwait(false);
                if (disambig != null) return disambig;
            }
            return SpaceRouteResult.MultiResult(
                new[] { top.Project.Id, second.Project.Id },
                Math.Max(top.Score, secondScore), 1,
                $"cross-domain '{top.Project.Name}'+'{second.Project.Name}'");
        }

        // ---------------- Слой 1: уверенный матч ----------------
        if (top.Score >= SwitchConfidence && margin >= SwitchMargin)
        {
            if (current != null && top.Project.Id == current.Id)
                return SpaceRouteResult.StayResult(1, "already-in-space", top.Score);
            return SpaceRouteResult.SwitchResult(top.Project.Id, top.Score, 1,
                $"matched '{top.Project.Name}' ({string.Join(",", top.Signals)})");
        }

        // ---------------- Слой 2: LLM-роутер при неоднозначности ----------------
        // 2.61.0: консультируем LLM всякий раз, когда Слой 1 не дал уверенного
        // ответа — семантический роутинг по смыслу («зазор в денежном потоке» →
        // Финансы, смена темы на лекарства → Здоровье), а не только при лексической
        // неоднозначности. Stay-мусор реплики уже отсеял Слой 0.
        if (_llmClassify != null)
        {
            var layer2 = await RouteWithLlmAsync(userUtterance, eligible, scores,
                                                 current, ct).ConfigureAwait(false);
            if (layer2 != null) return layer2;
        }

        return SpaceRouteResult.StayResult(1,
            $"weak-signal top={top.Score:F2} margin={margin:F2}", top.Score);
    }

    /// <summary>
    /// Обучение на ручном исправлении пользователя (чип «не то пространство»):
    /// информативные слова реплики идут в keywords целевого пространства и в
    /// negative_keywords ошибочного — повторное исправление не требуется,
    /// Слой 1 сразу маршрутизирует правильно.
    /// </summary>
    public async Task RecordManualCorrection(
        MemoryProject targetSpace, MemoryProject? wrongSpace, string userUtterance)
    {
        ArgumentNullException.ThrowIfNull(targetSpace);
        var keywords = SpaceTextScoring.ExtractLearnedKeywords(StripChannelLabel(userUtterance));
        if (keywords.Count == 0) return;

        var targetRules = SpaceTextScoring.ParseRules(targetSpace.AutoMatchRulesJson);
        var changed = false;
        foreach (var kw in keywords)
            changed |= SpaceTextScoring.AddUnique(targetRules.Keywords, kw);
        if (wrongSpace != null)
        {
            // Слова-стимулы правильного ответа — анти-сигнал для ошибочного.
            var wrongRules = SpaceTextScoring.ParseRules(wrongSpace.AutoMatchRulesJson);
            var wrongChanged = false;
            foreach (var kw in keywords)
                wrongChanged |= SpaceTextScoring.AddUnique(wrongRules.NegativeKeywords, kw);
            if (wrongChanged)
            {
                wrongSpace.AutoMatchRulesJson = SpaceTextScoring.SerializeRules(wrongRules);
                await _store.UpdateProjectAsync(wrongSpace).ConfigureAwait(false);
            }
        }
        if (changed)
        {
            targetSpace.AutoMatchRulesJson = SpaceTextScoring.SerializeRules(targetRules);
            await _store.UpdateProjectAsync(targetSpace).ConfigureAwait(false);
        }
        _log?.Info($"Space router: learned {keywords.Count} keyword(s) → " +
                   $"'{targetSpace.Name}'" +
                   (wrongSpace != null ? $" (negatives → '{wrongSpace.Name}')" : ""),
            LogCategory);
    }

    /// <summary>Снимает известную канальную метку в начале реплики («[secret] …»)
    /// — только для классификации/обучения; сама реплика в истории хранит метку.
    /// Неизвестные метки и текст внутри не трогаем.</summary>
    private static string StripChannelLabel(string? text)
    {
        var s = text ?? "";
        // Метки могут идти цепочкой/с пробелами — снимаем в цикле.
        for (var i = 0; i < 4; i++)
        {
            var t = s.TrimStart();
            if (!t.StartsWith("[secret]", StringComparison.OrdinalIgnoreCase))
                return t;
            s = t[8..];
        }
        return s.TrimStart();
    }

    /// <summary>Слой 0: короткая служебная/мета-реплика — не несёт темы.</summary>
    internal static bool IsMetaUtterance(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var normalized = QueryText.NormalizeForPhrase(QueryText.StripServiceMarkers(text));
        if (normalized.Length == 0) return true;
        // <4 содержательных символов («ок», «да», «hi») — не тема.
        if (normalized.Replace(" ", "").Length < 4) return true;
        if (MetaUtterances.Contains(normalized)) return true;
        // Фраза целиком из стоп-слов («как дела», «ну как ты») — мета.
        var informative = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !SpaceTextScoring.IsRouterStopWord(t)).ToList();
        if (informative.Count == 0) return true;
        return false;
    }

    // ---------------------------------------------------------------------

    private sealed record CandidateScore(MemoryProject Project, double Score, List<string> Signals);

    private async Task<List<CandidateScore>> ScoreCandidatesAsync(
        string utterance, List<MemoryProject> eligible, IReadOnlyList<MemoryPerson> people,
        long? currentId, CancellationToken ct)
    {
        var tokens = SpaceTextScoring.InformativeTokens(utterance);
        var allTokens = SpaceTextScoring.Tokenize(utterance);
        float[]? qv = null;
        if (_embeddings?.IsAvailable == true)
        {
            try { qv = await _embeddings.EmbedAsync(utterance, isQuery: true, ct)
                                       .ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log?.Warn($"Space router: embedding failed, lexical-only ({ex.Message})",
                    LogCategory);
            }
        }

        var result = new List<CandidateScore>(eligible.Count);
        foreach (var p in eligible)
        {
            var signals = new List<string>(8);
            double score = 0.0;
            var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);

            // Имя пространства.
            var nameTokens = SpaceTextScoring.Tokenize(p.Name);
            var nameHits = nameTokens.Count(nt => tokens.Any(t => SpaceTextScoring.TokenMatches(t, nt)));
            if (nameHits > 0) { score += 0.35 * nameHits; signals.Add("name"); }

            // Выученные правила.
            var kwHits = SpaceTextScoring.CountKeywordHits(tokens, rules.Keywords);
            if (kwHits > 0) { score += Math.Min(3, kwHits) * 0.30; signals.Add("rules"); }
            var negHits = SpaceTextScoring.CountKeywordHits(tokens, rules.NegativeKeywords);
            if (negHits > 0) { score -= Math.Min(3, negHits) * 0.35; signals.Add("neg"); }

            // Доменные семена 6 сфер (работает даже без эмбеддингов):
            // 1 хит = 0.50 (попадает в неоднозначность/Слой 2 и кросс-домен Multi),
            // 2 хита = 0.64 (в паре с 1 хитом другой сферы — Multi, отрыв 0.14 ≤ 0.15),
            // 3+ хита = 0.78+ (≥ SwitchConfidence 0.75 → уверенный Слой 1 без LLM).
            var seeds = SpaceTextScoring.DomainSeedsFor(p);
            if (seeds != null)
            {
                var seedHits = SpaceTextScoring.CountKeywordHits(tokens, seeds);
                if (seedHits > 0)
                {
                    score += 0.50 + Math.Min(3, seedHits - 1) * 0.14;
                    signals.Add("domain");
                }
            }

            // Описание и playbook — слабый текстовый сигнал.
            var descHits = SpaceTextScoring.CountKeywordHits(tokens,
                SpaceTextScoring.InformativeTokens(p.Description));
            if (descHits > 0) { score += Math.Min(2, descHits) * 0.12; signals.Add("desc"); }
            var playbookHits = SpaceTextScoring.CountKeywordHits(tokens,
                SpaceTextScoring.InformativeTokens(p.PlaybookMarkdown));
            if (playbookHits > 0) { score += Math.Min(2, playbookHits) * 0.08; signals.Add("playbook"); }

            // Заголовки окон из правил.
            var titleHits = SpaceTextScoring.CountKeywordHits(allTokens, rules.WindowTitles);
            if (titleHits > 0) { score += 0.20 * titleHits; signals.Add("title"); }

            // Люди: имена из правил + персоны, привязанные к пространству
            // (rules.PersonIds) или упомянувшие его в заметке.
            var peopleHits = SpaceTextScoring.CountKeywordHits(allTokens, rules.PeopleNames);
            foreach (var person in people)
            {
                var pNameTokens = SpaceTextScoring.Tokenize(person.Name);
                var nameMentioned = pNameTokens.Count > 0 &&
                    pNameTokens.All(nt => allTokens.Any(t => SpaceTextScoring.TokenMatches(t, nt)));
                if (!nameMentioned) continue;
                var linked = rules.PersonIds.Contains(person.Id)
                    || (!string.IsNullOrWhiteSpace(person.Notes)
                        && person.Notes.Contains(p.Name, StringComparison.OrdinalIgnoreCase));
                if (linked) { peopleHits++; signals.Add($"person:{person.Name}"); }
            }
            if (peopleHits > 0) { score += 0.40 * peopleHits; if (!signals.Contains("people")) signals.Add("people"); }

            // Файлы/папка WorkspacePath (не бросает, ≤64 имён).
            if (!string.IsNullOrWhiteSpace(p.WorkspacePath))
            {
                var fileHits = CountWorkspaceHits(p.WorkspacePath, tokens);
                if (fileHits > 0) { score += Math.Min(2, fileHits) * 0.12; signals.Add("files"); }
            }

            // E5-эмбеддинг описания пространства (0.5 веса, отрезок [0..0.5]).
            if (qv != null)
            {
                var pv = await GetSpaceVectorAsync(p, ct).ConfigureAwait(false);
                if (pv is { Length: > 0 })
                {
                    var cos = VectorMath.CosineSimilarity(qv, pv);
                    var mapped = Math.Clamp((cos - 0.72) / (0.95 - 0.72), 0.0, 1.0);
                    if (mapped > 0) { score += mapped * 0.50; signals.Add("emb"); }
                }
            }

            // Гистерезис: текущее пространство держит небольшой бонус.
            if (currentId.HasValue && p.Id == currentId.Value)
                score += CurrentSpaceBonus;

            if (score > 0.0)
                result.Add(new CandidateScore(p, Math.Min(score, 1.0), signals));
        }
        return result;
    }

    /// <summary>Безопасное перечисление имён файлов/папки WorkspacePath —
    /// никаких исключений на чужих/удалённых/недоступных путях.</summary>
    private static int CountWorkspaceHits(string workspacePath, IReadOnlyList<string> tokens)
    {
        try
        {
            var hits = 0;
            var dir = new DirectoryInfo(workspacePath);
            if (!dir.Exists) return 0;
            if (tokens.Any(t => SpaceTextScoring.TokenMatches(t,
                    QueryText.NormalizeForPhrase(dir.Name)))) hits++;
            var seen = 0;
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (++seen > WorkspaceListingCap) break;
                var nameNorm = QueryText.NormalizeForPhrase(
                    Path.GetFileNameWithoutExtension(entry.Name));
                if (nameNorm.Length == 0) continue;
                if (nameNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Any(nt => tokens.Any(t => SpaceTextScoring.TokenMatches(t, nt))))
                    hits++;
            }
            return hits;
        }
        catch (Exception) { return 0; } // IO/доступ — не маршрутный сигнал
    }

    /// <summary>Вектор описания пространства (кэш на ревизию store + тег модели;
    /// пустой вектор = «нет embed», векторная ветка не участвует).</summary>
    private async Task<float[]?> GetSpaceVectorAsync(MemoryProject p, CancellationToken ct)
    {
        lock (_vecLock)
        {
            var stamp = _store.DataRevision;
            var tag = _embeddings?.EmbeddingTag ?? "";
            if (_spaceVecStamp != stamp || _spaceVecTag != tag)
            {
                _spaceVecs.Clear();
                _spaceVecStamp = stamp;
                _spaceVecTag = tag;
            }
            if (_spaceVecs.TryGetValue(p.Id, out var cached))
                return cached;
        }
        try
        {
            var v = await _embeddings!.EmbedAsync(SpaceEmbeddingText(p),
                        isQuery: false, ct).ConfigureAwait(false)
                    ?? Array.Empty<float>();
            lock (_vecLock) _spaceVecs[p.Id] = v;
            return v;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            lock (_vecLock) _spaceVecs[p.Id] = Array.Empty<float>();
            return Array.Empty<float>();
        }
    }

    /// <summary>Текст для эмбеддинга пространства: имя + описание + playbook
    /// + выученные ключевые слова (компактно, одна строка).</summary>
    private static string SpaceEmbeddingText(MemoryProject p)
    {
        var rules = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson);
        var kw = rules.Keywords.Count > 0 ? " " + string.Join(" ", rules.Keywords) : "";
        var playbook = p.PlaybookMarkdown.Length > 300 ? p.PlaybookMarkdown[..300] : p.PlaybookMarkdown;
        return $"{p.Name} {p.Description} {playbook}{kw}".Trim();
    }

    /// <summary>Слой 2: короткий LLM-вызов с жёстким таймаутом 3 с; любой
    /// сбой/таймаут → null (вызывающий вернёт мягкий Stay — чат не блокируем).</summary>
    private async Task<SpaceRouteResult?> RouteWithLlmAsync(
        string utterance, List<MemoryProject> eligible,
        List<CandidateScore> scores, MemoryProject? current, CancellationToken ct)
    {
        var byId = eligible.ToDictionary(p => p.Id);
        var sb = new System.Text.StringBuilder();
        sb.Append("Классифицируй реплику пользователя по пространствам (сферам жизни). ")
          .Append("Маршрутизируй по СМЫСЛУ, а не по буквальным словам: разрыв в денежном ")
          .Append("потоке — про финансы, лекарства и симптомы — про здоровье, и т.п. ")
          .Append("Ответь строго одним из: space:<id> | multi:[<id1>,<id2>] | stay. Без пояснений.\n");
        sb.Append("Пространства:\n");
        foreach (var p in eligible)
        {
            sb.Append("- id:").Append(p.Id).Append(" \"").Append(p.Name).Append("\"")
              .Append(string.IsNullOrEmpty(p.Description) ? "" : $" — {p.Description}")
              .Append('\n');
            var seeds = SpaceTextScoring.DomainSeedsFor(p);
            if (seeds is { Length: > 0 })
                sb.Append("  темы: ").Append(string.Join(", ", seeds.Take(8))).Append('\n');
            var kws = SpaceTextScoring.ParseRules(p.AutoMatchRulesJson).Keywords;
            if (kws.Count > 0)
                sb.Append("  выучено: ").Append(string.Join(", ", kws.Take(8))).Append('\n');
        }
        if (current != null)
            sb.Append("Текущее пространство: id:").Append(current.Id)
              .Append(" \"").Append(current.Name).Append("\"\n");
        else
            sb.Append("Текущий контекст: Общий чат (без пространства)\n");
        sb.Append("Смена темы: если реплика явно про другую сферу — смело space:<id> ")
          .Append("этой сферы, даже когда текущая другая. stay — только если реплика ")
          .Append("продолжает текущую тему или тема неразличима.\n");
        sb.Append("Реплика: ").Append(utterance);

        string? raw;
        try
        {
            using var timeout = new CancellationTokenSource(LlmTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            raw = await _llmClassify!(sb.ToString(), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            _log?.Info("Space router: LLM layer timeout/error — graceful stay", LogCategory);
            return null;
        }
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var verdict = raw.Trim();
        if (verdict.StartsWith("space:", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(verdict[6..].Trim(), out var id)
                && byId.TryGetValue(id, out var p)) // IsIsolated отсечён eligible
                return SpaceRouteResult.SwitchResult(id, 0.9, 2, $"llm→{p.Name}");
            return null;
        }
        if (verdict.StartsWith("multi:", StringComparison.OrdinalIgnoreCase))
        {
            var inner = verdict[6..].Trim().Trim('[', ']', ' ');
            var ids = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                           .Select(s => long.TryParse(s, out var v) ? v : (long?)null)
                           .Where(v => v.HasValue && byId.ContainsKey(v.Value))
                           .Select(v => v!.Value)
                           .Distinct().Take(3).ToList();
            if (ids.Count >= 2)
                return SpaceRouteResult.MultiResult(ids, 0.8, 2, "llm→multi");
            if (ids.Count == 1)
                return SpaceRouteResult.SwitchResult(ids[0], 0.85, 2, "llm→single");
            return null;
        }
        if (verdict.StartsWith("stay", StringComparison.OrdinalIgnoreCase))
            return SpaceRouteResult.StayResult(2, "llm→stay");
        // Мусорный ответ модели — безопасный Stay.
        return null;
    }
}
