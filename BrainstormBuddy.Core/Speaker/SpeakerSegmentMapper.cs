namespace BrainstormBuddy.Core.Speaker;

/// <summary>
/// Чистая логика маппинга diar-сегментов на запрошенный диапазон: суммарное
/// пересечение по спикеру → доминирующий. Вынесена из NemotronDiarizer, чтобы
/// покрываться юнит-тестами без нативной dll. Детерминирована: при равном
/// overlap побеждает меньший номер спикера (фиксированный порядок обхода).
/// </summary>
internal static class SpeakerSegmentMapper
{
    /// <summary>
    /// Доминирующий спикер [onsetSec, endSec) по суммарному пересечению сегментов.
    /// Возвращает (speaker, coverage): coverage = суммарный overlap лучшего / длина range,
    /// в [0..1]. null — нет пересечений, пустой список или вырожденный range.
    /// </summary>
    internal static (int Speaker, double Coverage)? BestOverlapSpeaker(
        NemoDiarSegment[] segments, double onsetSec, double endSec)
    {
        var span = endSec - onsetSec;
        if (span <= 0 || segments.Length == 0)
            return null;

        var overlap = new Dictionary<int, double>();
        foreach (var s in segments)
        {
            var o = Math.Min(s.EndTime, endSec) - Math.Max(s.StartTime, onsetSec);
            if (o <= 0)
                continue;
            overlap[s.Speaker] = (overlap.TryGetValue(s.Speaker, out var cur) ? cur : 0) + o;
        }
        if (overlap.Count == 0)
            return null;

        var best = -1;
        var bestOverlap = 0.0;
        // OrderBy: при равном overlap детерминированно берём меньший speaker-id.
        foreach (var (speaker, o) in overlap.OrderBy(kv => kv.Key))
        {
            if (o > bestOverlap)
            {
                bestOverlap = o;
                best = speaker;
            }
        }
        return (best, Math.Min(1.0, bestOverlap / span));
    }

    /// <summary>
    /// Хронологическая раскладка спикеров ВНУТРИ диапазона [onsetSec, endSec):
    /// режем диапазон по границам пересекающихся сегментов, каждому подынтервалу
    /// — спикер по критериям: больше overlap → при равенстве сегмент, начавшийся
    /// ПОЗЖЕ (спикер, вошедший в разговор последним — случай «женская реплика
    /// внутри монолога S1»); далее — меньший id (детерминизм, как у
    /// BestOverlapSpeaker). Дыры (паузы без сегментов) отдаются предыдущему
    /// подынтервалу, ведущая дыра — первому озвученному: спаны покрывают весь
    /// диапазон без зазоров, соседние подынтервалы одного спикера склеены.
    /// null — нет пересечений, пустой список или вырожденный range.
    /// </summary>
    internal static (int Speaker, double StartSec, double EndSec)[]? SpeakerSpans(
        NemoDiarSegment[] segments, double onsetSec, double endSec)
    {
        if (endSec <= onsetSec || segments.Length == 0)
            return null;

        // Точки разреза — границы пересекающихся сегментов, клипнутые в диапазон.
        var points = new List<double>(segments.Length * 2 + 2) { onsetSec, endSec };
        foreach (var s in segments)
        {
            if (Math.Min(s.EndTime, endSec) - Math.Max(s.StartTime, onsetSec) <= 0)
                continue;
            if (s.StartTime > onsetSec && s.StartTime < endSec) points.Add(s.StartTime);
            if (s.EndTime > onsetSec && s.EndTime < endSec) points.Add(s.EndTime);
        }
        points.Sort();
        if (points.Count <= 2)
            return null; // нет пересекающихся сегментов — дыр и спанов нет

        const double eps = 1e-9;
        var spans = new List<(int Speaker, double StartSec, double EndSec)>();
        var anyVoiced = false;
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            if (b - a <= eps)
                continue; // дубль границы — не рождаем нулевых спанов

            var best = -1;
            var bestO = 0.0;
            var bestStart = 0.0;
            foreach (var s in segments)
            {
                var o = Math.Min(s.EndTime, b) - Math.Max(s.StartTime, a);
                // Порядок критериев: overlap ↓, затем поздний старт (вложенная
                // реплика последнего вошедшего спикера), затем меньший id.
                // best<0 — первый кандидат безусловно (иначе ведущая дыра
                // оставляла бы best=-1 и побеждала бы озвученный интервал).
                var take = best < 0
                    || o > bestO + eps
                    || (o > bestO - eps && s.StartTime > bestStart + eps)
                    || (o > bestO - eps && s.StartTime > bestStart - eps && s.Speaker < best);
                if (take)
                {
                    bestO = o;
                    bestStart = s.StartTime;
                    best = s.Speaker;
                }
            }
            if (bestO <= 0)
            {
                // Дыра: отдаём предыдущему спану (пауза внутри его реплики).
                if (spans.Count > 0)
                    spans[^1] = spans[^1] with { EndSec = b };
                continue;
            }
            anyVoiced = true;
            if (spans.Count > 0 && spans[^1].Speaker == best)
                spans[^1] = spans[^1] with { EndSec = b }; // склейка подряд
            else
                spans.Add((best, a, b));
        }
        if (!anyVoiced)
            return null;
        // Ведущая дыра (пауза до первого озвученного подынтервала) → первому
        // спану: покрытие диапазона остаётся сплошным.
        if (spans.Count > 0 && spans[0].StartSec > onsetSec)
            spans[0] = spans[0] with { StartSec = onsetSec };
        return spans.ToArray();
    }

    /// <summary>
    /// Устойчивый непрерывный участок per-frame argmax-голосования за спикера,
    /// не подтверждённый нативной сегментацией (sub-threshold: argmax есть,
    /// onset нативного гистерезиса не открыл кандидат-спан).
    /// </summary>
    internal readonly record struct SoftArgmaxRun(
        int Speaker, double StartSec, double EndSec, double MeanProb);

    /// <summary>
    /// Непрерывные раны одинакового argmax-спикера внутри [onsetSec, endSec) по
    /// per-frame вероятностям нативного стрима. Layout probs: кадр с глобальным
    /// индексом g (probsBase &lt;= g &lt; probsBase + probs.Length/nSpeakers)
    /// лежит в probs[(g - probsBase) * nSpeakers + spk]; время кадра g равно
    /// g * secPerFrame (та же шкала, что у сегментов). Run квалифицируется при
    /// длительности &gt;= minRunSec И средней argmax-вероятности &gt;=
    /// minMeanProb — отсекаем и короткие импульсы, и диффузный шум без явного
    /// победителя. Пороги — параметры обвязки Buddy, не нативного onset: сеть
    /// здесь уже проголосовала argmax'ом, мы лишь проверяем устойчивость.
    /// </summary>
    internal static SoftArgmaxRun[] SoftArgmaxRuns(
        ReadOnlySpan<float> probs, int nSpeakers, long probsBase, double secPerFrame,
        double onsetSec, double endSec, double minRunSec, double minMeanProb)
    {
        if (endSec <= onsetSec || nSpeakers <= 0 || secPerFrame <= 0 || probs.IsEmpty)
            return Array.Empty<SoftArgmaxRun>();
        var nFrames = probs.Length / nSpeakers;
        var g0 = Math.Max(probsBase, (long)Math.Floor(onsetSec / secPerFrame));
        var g1 = Math.Min(probsBase + nFrames, (long)Math.Ceiling(endSec / secPerFrame));
        if (g1 <= g0)
            return Array.Empty<SoftArgmaxRun>();

        var runs = new List<SoftArgmaxRun>();
        var runSpk = -1;
        var runStart = 0L;
        var runSum = 0.0;
        var runLen = 0L;

        void Flush(long gEnd)
        {
            if (runSpk < 0 || runLen <= 0)
                return;
            var dur = runLen * secPerFrame;
            var mean = runSum / runLen;
            // Индекс колонки probs — 0-based; id спикера — 1-based, как у
            // NemoDiarSegment (nemo-speech: speaker = колонка + 1).
            if (dur >= minRunSec && mean >= minMeanProb)
                runs.Add(new SoftArgmaxRun(runSpk + 1, runStart * secPerFrame, gEnd * secPerFrame, mean));
        }

        for (var g = g0; g < g1; g++)
        {
            var row = (int)(g - probsBase) * nSpeakers;
            var best = 0;
            var bestP = probs[row];
            for (var s = 1; s < nSpeakers; s++)
            {
                var p = probs[row + s];
                if (p > bestP)
                {
                    bestP = p;
                    best = s;
                }
            }
            if (best == runSpk)
            {
                runSum += bestP;
                runLen++;
            }
            else
            {
                Flush(g);
                runSpk = best;
                runStart = g;
                runSum = bestP;
                runLen = 1;
            }
        }
        Flush(g1);
        return runs.ToArray();
    }

    /// <summary>
    /// Доминирующий спикер по комбинированному покрытию: нативный overlap
    /// сегментов + soft-runs ТОЛЬКО в областях, не покрытых ни одним сегментом
    /// (внутри сегмента нативная уверенность уже решила — двойного счёта нет).
    /// Тай-брейк — меньший speaker-id, как у сегментной версии.
    /// </summary>
    internal static (int Speaker, double Coverage)? BestOverlapSpeaker(
        NemoDiarSegment[] segments, SoftArgmaxRun[] softRuns, double onsetSec, double endSec)
    {
        var span = endSec - onsetSec;
        if (span <= 0)
            return null;
        var overlap = new Dictionary<int, double>();
        foreach (var s in segments)
        {
            var o = Math.Min(s.EndTime, endSec) - Math.Max(s.StartTime, onsetSec);
            if (o <= 0)
                continue;
            overlap[s.Speaker] = (overlap.TryGetValue(s.Speaker, out var cur) ? cur : 0) + o;
        }
        foreach (var r in softRuns)
        {
            var free = UncoveredPart(segments, r.StartSec, r.EndSec, onsetSec, endSec);
            if (free <= 0)
                continue;
            overlap[r.Speaker] = (overlap.TryGetValue(r.Speaker, out var cur) ? cur : 0) + free;
        }
        if (overlap.Count == 0)
            return null;
        var best = -1;
        var bestOverlap = 0.0;
        foreach (var (speaker, o) in overlap.OrderBy(kv => kv.Key))
        {
            if (o > bestOverlap)
            {
                bestOverlap = o;
                best = speaker;
            }
        }
        return (best, Math.Min(1.0, bestOverlap / span));
    }

    /// <summary>
    /// Комбинированная раскладка [onsetSec, endSec): сегменты выигрывают внутри
    /// своего покрытия; soft-runs назначают спикера только областям БЕЗ
    /// сегментов; остаточные дыры — прежнему соседу, ведущая дыра — первому
    /// озвученному (сплошное покрытие, как у сегментной версии).
    /// </summary>
    internal static (int Speaker, double StartSec, double EndSec)[]? SpeakerSpans(
        NemoDiarSegment[] segments, SoftArgmaxRun[] softRuns, double onsetSec, double endSec)
    {
        if (endSec <= onsetSec)
            return null;
        var points = new List<double>((segments.Length + softRuns.Length) * 2 + 2) { onsetSec, endSec };
        foreach (var s in segments)
        {
            if (Math.Min(s.EndTime, endSec) - Math.Max(s.StartTime, onsetSec) <= 0)
                continue;
            if (s.StartTime > onsetSec && s.StartTime < endSec) points.Add(s.StartTime);
            if (s.EndTime > onsetSec && s.EndTime < endSec) points.Add(s.EndTime);
        }
        foreach (var r in softRuns)
        {
            if (Math.Min(r.EndSec, endSec) - Math.Max(r.StartSec, onsetSec) <= 0)
                continue;
            if (r.StartSec > onsetSec && r.StartSec < endSec) points.Add(r.StartSec);
            if (r.EndSec > onsetSec && r.EndSec < endSec) points.Add(r.EndSec);
        }
        points.Sort();
        if (points.Count <= 2)
            return null;

        const double eps = 1e-9;
        var spans = new List<(int Speaker, double StartSec, double EndSec)>();
        var anyVoiced = false;
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            if (b - a <= eps)
                continue;

            var best = -1;
            var bestO = 0.0;
            var bestStart = 0.0;
            foreach (var s in segments)
            {
                var o = Math.Min(s.EndTime, b) - Math.Max(s.StartTime, a);
                var take = best < 0
                    || o > bestO + eps
                    || (o > bestO - eps && s.StartTime > bestStart + eps)
                    || (o > bestO - eps && s.StartTime > bestStart - eps && s.Speaker < best);
                if (take)
                {
                    bestO = o;
                    bestStart = s.StartTime;
                    best = s.Speaker;
                }
            }
            if (bestO <= 0)
            {
                // Область без нативного сегмента: soft-run (длиннейший
                // подходящий); нет — дыра отдаётся предыдущему спану.
                var softBest = -1;
                var softO = 0.0;
                foreach (var r in softRuns)
                {
                    var o = Math.Min(r.EndSec, b) - Math.Max(r.StartSec, a);
                    if (o > softO)
                    {
                        softO = o;
                        softBest = r.Speaker;
                    }
                }
                if (softBest >= 0 && softO > 0)
                {
                    anyVoiced = true;
                    if (spans.Count > 0 && spans[^1].Speaker == softBest)
                        spans[^1] = spans[^1] with { EndSec = b };
                    else
                        spans.Add((softBest, a, b));
                }
                else if (spans.Count > 0)
                    spans[^1] = spans[^1] with { EndSec = b };
                continue;
            }
            anyVoiced = true;
            if (spans.Count > 0 && spans[^1].Speaker == best)
                spans[^1] = spans[^1] with { EndSec = b };
            else
                spans.Add((best, a, b));
        }
        if (!anyVoiced)
            return null;
        if (spans.Count > 0 && spans[0].StartSec > onsetSec)
            spans[0] = spans[0] with { StartSec = onsetSec };
        return spans.ToArray();
    }

    // Суммарная длина частей [a,b), не покрытых ни одним сегментом, внутри
    // [onsetSec,endSec).
    private static double UncoveredPart(
        NemoDiarSegment[] segments, double a, double b, double onsetSec, double endSec)
    {
        a = Math.Max(a, onsetSec);
        b = Math.Min(b, endSec);
        if (b <= a)
            return 0;
        var cuts = new List<(double S, double E)>();
        foreach (var s in segments)
        {
            var cs = Math.Max(s.StartTime, a);
            var ce = Math.Min(s.EndTime, b);
            if (ce > cs)
                cuts.Add((cs, ce));
        }
        if (cuts.Count == 0)
            return b - a;
        cuts.Sort((x, y) => x.S.CompareTo(y.S));
        var free = 0.0;
        var cursor = a;
        foreach (var (cs, ce) in cuts)
        {
            if (cs > cursor)
                free += cs - cursor;
            cursor = Math.Max(cursor, ce);
        }
        if (b > cursor)
            free += b - cursor;
        return free;
    }
}
