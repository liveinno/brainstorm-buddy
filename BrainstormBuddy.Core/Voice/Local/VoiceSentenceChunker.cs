using System.Text;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Потоковый нарезчик текстовых дельт LLM на фразы для TTS (Этап 2, §3.2).
/// Минимизирует задержку до первого звука: фраза эмитится по первому «сильному»
/// знаку препинания (., !, ?) или по запятой/двоеточию/тире/«…», когда в
/// накопленном сегменте уже есть <see cref="MinWordsBeforeComma"/> слов.
///
/// Склейка коротких фрагментов: сегмент короче <see cref="MinHoldableChars"/>
/// символов, закрытый слабой границей (запятая, двоеточие, «;», «…», тире,
/// перенос строки), НЕ эмитится — копится дальше и сливается с продолжением
/// до ближайшей более длинной слабой границы или любой сильной (. ! ?).
/// Silero v4 на однословных фрагментах («Понял:», «Уточни, —») звучит
/// роботично и «дрожит» по питчу; сшивка соседних клауз убирает дрожь и
/// щелчки на стыках. Полные предложения эмитятся без задержки — TTFB
/// не страдает.
///
/// Не режет: десятичные и версии (3.14, 2.44.0), сокращения и инициалы
/// (т.д., г., e.g., И.), токены-домены/пути/символы (example.com, v4_ru.pt,
/// x_vector_only), дефисы внутри слов. Знак препинания в КОНЦЕ буфера (кроме
/// !, ?, …) считается неподтверждённым и ждёт следующую дельту — иначе «3.»
/// перед «14» или «т.» перед «д.» резалось бы по фрагментам.
///
/// Чанкер не трогает сам текст: вырезанные фразы возвращаются как есть
/// (сохраняют Markdown/URL для чата); очистку перед TTS делает
/// <see cref="IVoiceSpeechSanitizer"/>.
/// </summary>
public sealed class VoiceSentenceChunker : IVoiceSentenceChunker
{

    /// <summary>Порог слов, после которого запятая считается смысловой паузой (середина диапазона 4–6 из ТЗ).</summary>
    public const int MinWordsBeforeComma = 5;

    /// <summary>Минимум слов в сегменте, чтобы перевод строки стал границей фразы (иначе заголовок прилипнет к тексту).</summary>
    private const int MinWordsBeforeNewline = 3;

    /// <summary>
    /// Минимум символов в сегменте, закрытом слабой границей (, : ; — – … \n),
    /// чтобы он эмитился отдельной фразой. Короче — удерживается и сливается с
    /// продолжением (короткие TTS-фрагменты звучат «дрожаще»).
    /// </summary>
    public const int MinHoldableChars = 20;

    private static readonly char[] s_closingMarks = { ')', ']', '}', '"', '\'', '»', '›', '*', '`', '_' };

    /// <summary>
    /// Сокращения после которых точка не заканчивает предложение. Токен
    /// нормализуется без хвостовой точки, поэтому «т.д.» хранится как «т.д».
    /// </summary>
    private static readonly HashSet<string> s_abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        // русские
        "т", "т.д", "т.е", "т.к", "т.п", "т.о", "т.н", "т.г", "т.с", "т.об", "т.ч", "т.щ",
        "и.т.д", "и.т.п", "и.т.е", "и.т.н", "и.о",
        "г", "гг", "в", "вв", "с", "стр", "им", "рис", "гл", "абз", "пр",
        "см", "напр", "др", "проф", "доц", "акад", "ч", "мин", "сек",
        "н.э", "р.х", "м.н", "ул", "обл", "г.о", "р-н", "мкр", "пос", "гор",
        // английские
        "e.g", "i.e", "etc", "vs", "viz", "approx", "inc", "ltd", "corp", "jr", "sr",
        "mr", "mrs", "ms", "dr", "st", "mt", "fig", "eq", "no", "nos", "vol", "pp",
        "rev", "ref", "al", "u.s", "u.k", "d.c"
    };

    private readonly StringBuilder _buf = new();

    /// <summary>
    /// Индекс самого раннего «незакрытого» кандидата (знак в конце буфера,
    /// ожидающий следующего символа). Неподтверждённые знаки перепроверяются
    /// на следующей дельте — навсегда пропускаются только знаки, уже
    /// определённые как не-границы.
    /// </summary>
    private int _resumeAt;

    /// <inheritdoc />
    public IReadOnlyList<string> Push(ReadOnlySpan<char> textDelta)
    {
        var ready = new List<string>();
        if (textDelta.IsEmpty)
            return ready;

        _buf.Append(textDelta);
        var emitFrom = 0;
        var searchFrom = Math.Min(_resumeAt, _buf.Length);
        var deferredAt = -1;
        while (TryFindBoundary(_buf, searchFrom, out var boundaryEnd, out deferredAt))
        {
            var segment = _buf.ToString(emitFrom, boundaryEnd - emitFrom).Trim();
            searchFrom = boundaryEnd < _buf.Length && _buf[boundaryEnd] == '\n'
                ? boundaryEnd + 1
                : Math.Max(boundaryEnd, searchFrom + 1); // следующая граница всегда строго дальше (и перешагиваем '\n')
            if (segment.Length == 0)
            {
                emitFrom = boundaryEnd; // выкидываем whitespace-only голову
                continue;
            }

            // Склейка коротких фрагментов: сегмент короче MinHoldableChars,
            // закрытый СЛАБОЙ границей (запятая/двоеточие/тире/«…»/перенос
            // строки), НЕ эмитится — emitFrom не двигается, и следующий
            // сегмент поглотит его (слив с продолжением до ближайшей более
            // длинной или сильной границы). Однословные клаузы Silero
            // произносит роботично с «дрожью» питча — склейка даёт устойчивый
            // интонационный контур. Полные предложения (. ! ?) эмитятся без
            // задержки — TTFB не страдает.
            if (segment.Length < MinHoldableChars && EndsAtWeakBoundary(_buf, boundaryEnd))
                continue;

            if (CountAlnum(segment) > 0)
                ready.Add(segment);
            else if (ready.Count > 0)
                ready[^1] += segment; // осиротевшие «!», «»» — к предыдущей фразе
            // пунктуация без предыдущей фразы и без букв — пропускаем

            emitFrom = boundaryEnd;
        }

        if (emitFrom > 0)
        {
            _buf.Remove(0, emitFrom);
            while (_buf.Length > 0 && char.IsWhiteSpace(_buf[0]))
                _buf.Remove(0, 1);
        }

        // deferredAt — координата до-удалённого буфера: смещаем на emitFrom.
        _resumeAt = deferredAt >= 0 ? Math.Max(0, deferredAt - emitFrom) : _buf.Length;
        return ready;
    }

    /// <inheritdoc />
    public string? Flush()
    {
        var tail = _buf.ToString().Trim();
        _buf.Clear();
        _resumeAt = 0;
        return tail.Length > 0 ? tail : null;
    }

    /// <inheritdoc />
    public void Reset()
    {
        _buf.Clear();
        _resumeAt = 0;
    }

    /// <summary>
    /// True, если найденная граница — слабая (запятая, двоеточие, «;», тире,
    /// «…» или перенос строки). Сильные (. ! ?) всегда эмитят сразу.
    /// Граница по '\n' определяется символом ПОСЛЕ конца фразы (сам '\n' в
    /// сегмент не входит).
    /// </summary>
    private static bool EndsAtWeakBoundary(StringBuilder buf, int boundaryEnd)
    {
        var i = boundaryEnd - 1;
        while (i >= 0 && IsClosingMark(buf[i]))
            i--;
        if (i < 0) return false;
        var c = buf[i];
        if (c is '.' or '!' or '?')
            return false; // сильный терминатор — эмитим без задержки
        if (c is ',' or ':' or ';' or '—' or '–' or '…')
            return true;
        // Граница по переводу строки: '\n' идёт следом за концом фразы.
        return boundaryEnd < buf.Length && buf[boundaryEnd] == '\n';
    }

    // ── Поиск границы ───────────────────────────────────────────────────────

    /// <summary>Точность кандидата на границу.</summary>
    private enum Verdict { No, Boundary, Deferred }

    /// <summary>
    /// Ищет позицию конца фразы (сразу после знака препинания и его закрывающих
    /// кавычек/скобок). false, если границ в буфере нет или единственный кандидат
    /// упирается в конец буфера (deferredAt — индекс этого кандидата, -1 если
    /// кандидатов вообще не было: пересканировать нужно только в первом случае).
    /// </summary>

    // ── Поиск границы ───────────────────────────────────────────────────────

    /// <summary>
    /// Ищет позицию конца фразы (сразу после знака препинания и его закрывающих
    /// кавычек/скобок). false, если границ в буфере нет или единственный кандидат
    /// упирается в конец буфера (неподтверждённая пунктуация).
    /// </summary>
    private static bool TryFindBoundary(StringBuilder buf, int startAt, out int endExclusive, out int deferredAt)
    {
        endExclusive = -1;
        deferredAt = -1;
        for (var i = startAt; i < buf.Length; i++)
        {
            var c = buf[i];
            int boundary;
            switch (c)
            {
                case '!':
                case '?':
                    boundary = TryPunctRunEnd(buf, i);
                    break;
                case '…':
                    boundary = i;
                    break;
                case '.':
                    switch (DotVerdict(buf, i))
                    {
                        case Verdict.No: continue;
                        case Verdict.Deferred: deferredAt = i; return false;
                    }
                    boundary = i;
                    break;
                case ',':
                    // «3,14» и «a,b» не режем — запятая-граница обязана завершать слово.
                    // Запятая в конце буфера неподтверждена: следующий символ может
                    // оказаться цифрой/буквой, тогда это не граница.
                    if (i + 1 >= buf.Length)
                    {
                        if (CountWords(buf, 0, i) >= MinWordsBeforeComma)
                        { deferredAt = i; return false; }
                        continue;
                    }
                    if (!IsWordEndFollower(buf[i + 1]) ||
                        CountWords(buf, 0, i) < MinWordsBeforeComma)
                        continue;
                    boundary = i;
                    break;
                case ':':
                case ';':
                    // «https://», «12:30» и «a;b» не режем — знак-граница завершает слово.
                    if (i + 1 >= buf.Length)
                    {
                        if (CountAlnum(buf, 0, i) > 0)
                        { deferredAt = i; return false; }
                        continue;
                    }
                    if (!IsWordEndFollower(buf[i + 1]) || CountAlnum(buf, 0, i) == 0)
                        continue;
                    boundary = i;
                    break;
                case '—':
                case '–':
                    if (!IsStandaloneDash(buf, i) || CountAlnum(buf, 0, i) == 0)
                        continue;
                    if (i >= buf.Length - 1)
                    { deferredAt = i; return false; }
                    boundary = i;
                    break;
                case '\n':
                    // '\n' не включаем в фразу; заголовки/маркеры списков прилипают к следующей фразе.
                    if (CountWords(buf, 0, i) < MinWordsBeforeNewline)
                        continue;
                    if (i >= buf.Length - 1)
                    { deferredAt = i; return false; }
                    endExclusive = ExtendThroughClosers(buf, i);
                    return true;
                default:
                    continue;
            }

            // Знак в конце буфера неподтверждён: следующая дельта может показать
            // сокращение («т.» + «д.»), дробь («3.» + «14») или продолжение
            // пунктуации. Исключение — безусловные !, ?, … (продолжения не меняют фразу).
            if (i >= buf.Length - 1 && c is not ('!' or '?' or '…'))
            {
                deferredAt = i;
                return false; // ждём продолжения потока
            }

            endExclusive = ExtendThroughClosers(buf, boundary + 1);
            return true;
        }
        return false;
    }

    /// <summary>Позиция последнего знака в серии «?!», «!!!», «??!» — режем после всей серии.</summary>
    private static int TryPunctRunEnd(StringBuilder buf, int i)
    {
        var last = i;
        for (var j = i + 1; j < buf.Length && (buf[j] == '!' || buf[j] == '?'); j++)
            last = j;
        return last;
    }

    /// <summary>Расширяет конец фразы через закрывающие кавычки/скобки/звёздочки (фраза «Привет!» режется после »).</summary>
    private static int ExtendThroughClosers(StringBuilder buf, int from)
    {
        var end = from;
        while (end < buf.Length && IsClosingMark(buf[end]))
            end++;
        return end;
    }

    private static bool IsClosingMark(char c) => Array.IndexOf(s_closingMarks, c) >= 0;

    /// <summary>Символ, подтверждающий конец слова после , : ; (пробел, перевод строки или закрывающая кавычка).</summary>
    private static bool IsWordEndFollower(char c) => char.IsWhiteSpace(c) || IsClosingMark(c);

    /// <summary>
    /// Точка — граница предложения. No: внутри токена (3.14, 2.44.0, example.com,
    /// т.д., инициал). Deferred: последний символ буфера или дальше только
    /// пробелы/закрывающие знаки — резолюция придёт со следующей дельтой.
    /// Boundary: за точкой пробел и заглавная буква/открывающая скобка.
    /// </summary>
    private static Verdict DotVerdict(StringBuilder buf, int i)
    {
        if (i >= buf.Length - 1)
            return Verdict.Deferred;

        var next = buf[i + 1];
        if (!char.IsWhiteSpace(next) && !IsClosingMark(next))
            return Verdict.No; // 3.14, 2.44.0, example.com, т.д, x.pt — продолжение токена

        var token = LastWordToken(buf, i);
        if (token is not null)
        {
            if (token.Length == 1)
                return Verdict.No; // инициал «И.», «А.»
            if (s_abbreviations.Contains(token))
                return Verdict.No;
        }

        // Следующий значимый символ: пропускаем пробелы и закрывающие знаки.
        // Регистр буквы не проверяем: инициалы («И.») и сокращения («т.», «ул.»,
        // «e.g.») уже отсечены токен-чеками выше, а требование заглавной ломало
        // реальный кейс — «...ответа. ещё слова» никогда не эмитилось, и TTS
        // голодал до конца стрима (модели пишут продолжения со строчной).
        for (var j = i + 1; j < buf.Length; j++)
        {
            var c = buf[j];
            if (char.IsWhiteSpace(c) || IsClosingMark(c))
                continue;
            return Verdict.Boundary;
        }
        return Verdict.Deferred; // «фраза.» «фраза. » в конце буфера — ждём
    }

    /// <summary>Тире — граница, только если оно отделено пробелом от предыдущего слова (иначе это дефис/диапазон).</summary>
    private static bool IsStandaloneDash(StringBuilder buf, int i)
        => i == 0 || char.IsWhiteSpace(buf[i - 1]);

    /// <summary>Последнее «слово» перед позицией (для проверки сокращений и инициалов).</summary>
    private static string? LastWordToken(StringBuilder buf, int endExclusive)
    {
        var end = endExclusive;
        var start = end;
        while (start > 0)
        {
            var c = buf[start - 1];
            if (char.IsLetterOrDigit(c) || c == '.')
            {
                start--;
                continue;
            }
            break;
        }
        if (start == end)
            return null;
        return buf.ToString(start, end - start).TrimEnd('.');
    }

    private static int CountAlnum(StringBuilder buf, int start, int endExclusive)
    {
        var count = 0;
        for (var i = start; i < endExclusive && i < buf.Length; i++)
            if (char.IsLetterOrDigit(buf[i]))
                count++;
        return count;
    }

    private static int CountAlnum(string s)
    {
        var count = 0;
        foreach (var c in s)
            if (char.IsLetterOrDigit(c))
                count++;
        return count;
    }

    /// <summary>Слово — максимальная последовательность букв/цифр/дефисов/апострофов (внутри слова).</summary>
    private static int CountWords(StringBuilder buf, int start, int endExclusive)
    {
        var words = 0;
        var inWord = false;
        for (var i = start; i < endExclusive && i < buf.Length; i++)
        {
            var c = buf[i];
            var wordChar = char.IsLetterOrDigit(c) || (inWord && (c == '-' || c == '\'' || c == '_'));
            if (wordChar && !inWord)
            {
                words++;
                inWord = true;
            }
            else if (!wordChar)
            {
                inWord = false;
            }
        }
        return words;
    }
}
