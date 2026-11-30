using System.Text;


namespace BrainstormBuddy.Memory;

/// <summary>
/// Нормализация имён людей и сопоставление слов кириллица &lt;-&gt; латиница.
///
/// Общая точка для двух задач (BB-085, Image #3 + #6):
/// - дедуп «Людей»: <see cref="NameKey"/>/<see cref="FoldedTokens"/> дают
///   кросс-алфавитный ключ («Есения Романова» == «Yesenia Romanova»), а
///   <see cref="StripVerbTail"/>/<see cref="LooksLikeVerbTail"/> отрезают
///   глагольные хвосты («Yesenia Romanova заявила» -&gt; «Yesenia Romanova»);
/// - голосовой поиск по памяти: <see cref="SearchWordVariants"/> и
///   <see cref="WordEquivalent"/> покрывают падежи/транслит
///   («Есению», «Есении», «о Есении» -&gt; «Yesenia», «Есения»).
///
/// Транслитерация детерминированная (без LLM), только для сопоставления —
/// исходное написание имён нигде не перезаписывается.
/// </summary>
internal static class PersonNameNormalizer
{
    private const int MinStemMatch = 4;

    /// <summary>Слова имени/текста: буквы/цифры/апострофы, дефисы и скобки — разделители.</summary>
    public static List<string> Words(string? name)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(name)) return list;
        var sb = new StringBuilder();
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch) || ch is '\'' or '’')
            {
                sb.Append(ch);
            }
            else
            {
                Flush(sb, list);
            }
        }
        Flush(sb, list);
        return list;
    }

    private static void Flush(StringBuilder sb, List<string> list)
    {
        if (sb.Length == 0) return;
        var w = sb.ToString().Trim('\'', '’');
        sb.Clear();
        if (w.Length > 0) list.Add(w);
    }

    /// <summary>Lower + ё→е (до транслитерации/фолдинга).</summary>
    public static string NormWord(string word)
    {
        var s = word.Trim('\'', '’').ToLowerInvariant();
        return s.Replace('ё', 'е');
    }

    /// <summary>true, если слово кириллическое.</summary>
    public static bool IsCyrillic(string word)
    {
        foreach (var c in word)
            if (c is >= 'а' and <= 'я' or 'ё' or >= 'А' and <= 'Я' or 'Ё') return true;
        return false;
    }

    // ---------- RU -> LAT ----------

    /// <summary>
    /// Базовая транслитерация кириллицы в латиницу (йотованные гласные без y-апекса:
    /// «есения» -&gt; «esenia», «юлия» -&gt; «uliia»). Для сопоставления, не для показа.
    /// </summary>
    public static string TransliterateSimple(string cyrillicLower)
    {
        var sb = new StringBuilder(cyrillicLower.Length + 4);
        foreach (var c in cyrillicLower)
        {
            switch (c)
            {
                case 'а': sb.Append('a'); break;
                case 'б': sb.Append('b'); break;
                case 'в': sb.Append('v'); break;
                case 'г': sb.Append('g'); break;
                case 'д': sb.Append('d'); break;
                case 'е': sb.Append('e'); break;
                case 'ж': sb.Append("zh"); break;
                case 'з': sb.Append('z'); break;
                case 'и': sb.Append('i'); break;
                case 'й': sb.Append('i'); break;
                case 'к': sb.Append('k'); break;
                case 'л': sb.Append('l'); break;
                case 'м': sb.Append('m'); break;
                case 'н': sb.Append('n'); break;
                case 'о': sb.Append('o'); break;
                case 'п': sb.Append('p'); break;
                case 'р': sb.Append('r'); break;
                case 'с': sb.Append('s'); break;
                case 'т': sb.Append('t'); break;
                case 'у': sb.Append('u'); break;
                case 'ф': sb.Append('f'); break;
                case 'х': sb.Append("kh"); break;
                case 'ц': sb.Append("ts"); break;
                case 'ч': sb.Append("ch"); break;
                case 'ш': sb.Append("sh"); break;
                case 'щ': sb.Append("shch"); break;
                case 'ъ': break;
                case 'ы': sb.Append('y'); break;
                case 'ь': break;
                case 'э': sb.Append('e'); break;
                case 'ю': sb.Append('u'); break;
                case 'я': sb.Append('a'); break;
                case 'ё': sb.Append('e'); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Йотованная транслитерация: «есения» -&gt; «yesenia», «юлия» -&gt; «yuliya», «яна» -&gt; «yana».
    /// Йотация применяется в начале слова и после гласных/ь/ъ.
    /// </summary>
    public static string TransliterateYotated(string cyrillicLower)
    {
        var sb = new StringBuilder(cyrillicLower.Length + 4);
        var prevVowelOrStart = true;
        foreach (var c in cyrillicLower)
        {
            switch (c)
            {
                case 'е': sb.Append(prevVowelOrStart ? "ye" : "e"); prevVowelOrStart = true; break;
                case 'ё': sb.Append(prevVowelOrStart ? "yo" : "o"); prevVowelOrStart = true; break;
                case 'ю': sb.Append(prevVowelOrStart ? "yu" : "u"); prevVowelOrStart = true; break;
                case 'я': sb.Append(prevVowelOrStart ? "ya" : "a"); prevVowelOrStart = true; break;
                case 'а': sb.Append('a'); prevVowelOrStart = true; break;
                case 'и': sb.Append('i'); prevVowelOrStart = true; break;
                case 'о': sb.Append('o'); prevVowelOrStart = true; break;
                case 'у': sb.Append('u'); prevVowelOrStart = true; break;
                case 'ы': sb.Append('y'); prevVowelOrStart = true; break;
                case 'э': sb.Append('e'); prevVowelOrStart = true; break;
                case 'ь': case 'ъ': prevVowelOrStart = true; break;
                case 'й': sb.Append('y'); prevVowelOrStart = false; break;
                case 'б': sb.Append('b'); prevVowelOrStart = false; break;
                case 'в': sb.Append('v'); prevVowelOrStart = false; break;
                case 'г': sb.Append('g'); prevVowelOrStart = false; break;
                case 'д': sb.Append('d'); prevVowelOrStart = false; break;
                case 'ж': sb.Append("zh"); prevVowelOrStart = false; break;
                case 'з': sb.Append('z'); prevVowelOrStart = false; break;
                case 'к': sb.Append('k'); prevVowelOrStart = false; break;
                case 'л': sb.Append('l'); prevVowelOrStart = false; break;
                case 'м': sb.Append('m'); prevVowelOrStart = false; break;
                case 'н': sb.Append('n'); prevVowelOrStart = false; break;
                case 'п': sb.Append('p'); prevVowelOrStart = false; break;
                case 'р': sb.Append('r'); prevVowelOrStart = false; break;
                case 'с': sb.Append('s'); prevVowelOrStart = false; break;
                case 'т': sb.Append('t'); prevVowelOrStart = false; break;
                case 'ф': sb.Append('f'); prevVowelOrStart = false; break;
                case 'х': sb.Append("kh"); prevVowelOrStart = false; break;
                case 'ц': sb.Append("ts"); prevVowelOrStart = false; break;
                case 'ч': sb.Append("ch"); prevVowelOrStart = false; break;
                case 'ш': sb.Append("sh"); prevVowelOrStart = false; break;
                case 'щ': sb.Append("shch"); prevVowelOrStart = false; break;
                default:
                    sb.Append(c);
                    prevVowelOrStart = !char.IsLetterOrDigit(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Латиница -&gt; кириллица (best-effort, для поиска по имени написанному латиницей).</summary>
    public static string LatinToCyrillic(string latinLower)
    {
        var s = latinLower;
        // диграфы/полиграфы — до одиночных замен
        s = s.Replace("shch", "щ").Replace("sch", "щ")
             .Replace("zh", "ж").Replace("kh", "х").Replace("ts", "ц")
             .Replace("ch", "ч").Replace("sh", "ш").Replace("ph", "ф")
             .Replace("ya", "я").Replace("yu", "ю").Replace("ye", "е").Replace("yo", "ё")
             .Replace("iy", "ий");
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == 'x') { sb.Append("кс"); continue; }
            sb.Append(c switch
            {
                'a' => 'а', 'b' => 'б', 'c' => 'к', 'd' => 'д', 'e' => 'е',
                'f' => 'ф', 'g' => 'г', 'h' => 'х', 'i' => 'и', 'j' => 'й',
                'k' => 'к', 'l' => 'л', 'm' => 'м', 'n' => 'н', 'o' => 'о',
                'p' => 'п', 'q' => 'к', 'r' => 'р', 's' => 'с', 't' => 'т',
                'u' => 'у', 'v' => 'в', 'w' => 'в', 'y' => 'и',
                'z' => 'з',
                _ => c
            });
        }
        return sb.ToString();
    }

    /// <summary>
    /// Канонизация латинского написания: схлопывает варианты транслита
    /// («yesenia»/«esenia»/«eseniya» -&gt; «esenia», «aleksandr»/«alexandr» -&gt; «aleksandr»).
    /// Порядок замен важен — сначала длинные диграфы.
    /// </summary>
    public static string FoldLatin(string latinLower)
    {
        if (latinLower.Length == 0) return latinLower;
        var s = latinLower;
        if (s.Length > 1 && s[0] == 'y')
        {
            var c1 = s[1];
            if (c1 == 'e') s = "e" + s[2..];
            else if (c1 == 'u') s = "yu" + s[2..];
            else if (c1 == 'a') s = "ya" + s[2..];
            else if (c1 == 'o') s = "o" + s[2..];
        }
        s = s.Replace("shch", "s").Replace("sch", "s").Replace("sh", "s")
             .Replace("zh", "z").Replace("kh", "h").Replace("ch", "c")
             .Replace("ph", "f").Replace("th", "t").Replace("ck", "k")
             .Replace("qu", "k").Replace("ee", "i").Replace("oo", "u")
             .Replace("x", "ks");
        s = s.Replace("yi", "i").Replace("yj", "i");
        s = s.Replace("iy", "i").Replace("ij", "i");
        s = s.Replace('j', 'i');
        s = s.Replace('w', 'v');
        s = s.Replace("yu", "u").Replace("ya", "a");
        s = s.Replace('y', 'i');
        s = s.Replace("ci", "si").Replace("cy", "si").Replace("ce", "se");
        s = s.Replace('c', 'k');
        return s;
    }

    /// <summary>Канонический ключ имени целиком (кросс-алфавитный): слова -&gt; fold -&gt; join.</summary>
    public static string NameKey(string? name)
    {
        var words = Words(name);
        if (words.Count == 0) return "";
        var parts = new string[words.Count];
        for (var i = 0; i < words.Count; i++)
            parts[i] = FoldedWord(words[i]);
        return string.Join(' ', parts);
    }

    /// <summary>Канонические (сложенные) токены имени/фразы — для токенных сравнений.</summary>
    public static List<string> FoldedTokens(string? name)
    {
        var words = Words(name);
        var list = new List<string>(words.Count);
        foreach (var w in words) list.Add(FoldedWord(w));
        return list;
    }

    /// <summary>Одно слово -&gt; каноническая латинская форма (кириллица транслитерируется).</summary>
    public static string FoldedWord(string word)
    {
        var n = NormWord(word);
        return FoldLatin(IsCyrillic(n) ? TransliterateSimple(n) : n);
    }

    // ---------- сопоставление слов ----------

    /// <summary>
    /// Эквивалентность двух слов имени: канонические формы равны или совпадают
    /// по префиксу-основе ≥ <see cref="MinStemMatch"/> (падежи: «есению»≈«есения»).
    /// </summary>
    public static bool WordEquivalent(string a, string b)
    {
        var fa = FoldedWord(a);
        var fb = FoldedWord(b);
        if (fa.Length == 0 || fb.Length == 0) return false;
        if (fa == fb) return true;
        var min = Math.Min(fa.Length, fb.Length);
        if (min < MinStemMatch) return false;
        var i = 0;
        while (i < min && fa[i] == fb[i]) i++;
        return i >= MinStemMatch;
    }

    /// <summary>
    /// Варианты написания слова для расширенного поиска: оригинал (lower),
    /// транслиты в обе стороны (simple + yotated) и каноническая форма.
    /// </summary>
    public static HashSet<string> SearchWordVariants(string word)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var n = NormWord(word);
        if (n.Length == 0) return set;
        set.Add(n);
        if (IsCyrillic(n))
        {
            var simple = TransliterateSimple(n);
            set.Add(simple);
            set.Add(TransliterateYotated(n));
            set.Add(FoldLatin(simple));
        }
        else
        {
            set.Add(FoldLatin(n));
            set.Add(LatinToCyrillic(n));
        }
        return set;
    }

    // ---------- глагольные хвосты ----------

    /// <summary>RU-слова-маркеры действий/предикатов, которые LLM приписывает к имени человека.</summary>
    private static readonly HashSet<string> VerbWords = new(StringComparer.Ordinal)
    {
        "заявила", "заявил", "заявили", "заявляет", "заявляют", "заявилa",
        "хочет", "хотят", "хотел", "хотела", "хотели",
        "сказал", "сказала", "сказали", "сказать", "говорит", "говорила", "говорил", "говорят", "говорить",
        "спросил", "спросила", "спросили", "спрашивает", "спрашивал", "спрашивала", "спросить",
        "спрашивал,", // защита: пунктуация режется Words(), но на всякий случай
        "задаёт", "задает", "задала", "задал", "задают", "задаётся", "задается", "задался", "задавался",
        "сообщил", "сообщила", "сообщили", "сообщает", "сообщают",
        "рассказал", "рассказала", "рассказали", "рассказывает", "расскажет", "рассказать",
        "думает", "думал", "думала", "думают", "подумал", "подумала",
        "попросил", "попросила", "попросили", "просил", "просила", "просит", "просят", "попросить",
        "написал", "написала", "написали", "пишет", "пишут", "написать",
        "ответил", "ответила", "ответили", "отвечает", "отвечают", "ответить",
        "предложил", "предложила", "предложили", "предлагает", "предлагают", "предложить",
        "упомянул", "упомянула", "упомянули", "упоминает",
        "интересуется", "интересовался", "интересовалась", "интересуются",
        "сомневается", "сомневаются", "сомневался",
        "решил", "решила", "решили", "решает", "решают",
        "прислал", "прислала", "прислали", "присылает",
        "отправил", "отправила", "отправили", "отправляет",
        "добавил", "добавила", "добавили", "добавляет",
        "уточнил", "уточнила", "уточнили", "уточняет", "уточняют",
        "заметил", "заметила", "заметили", "замечает",
        "подчеркнул", "подчеркнула", "подчеркнули",
        "возразил", "возразила", "возражает",
        "жалуется", "жаловался", "жаловалась", "жалуются",
        "волнуется", "волновался", "волновалась",
        "согласился", "согласилась", "согласились", "соглашается",
        "отказался", "отказалась", "отказались", "отказывается",
        "планирует", "планируют", "планировал", "планировала",
        "собирается", "собирался", "собиралась",
        "позвал", "позвала", "позвали", "зовёт", "зовет", "пригласил", "пригласила", "приглашает",
        "обещал", "обещала", "обещали", "обещает",
        "просит,", "вопросом", "вопросами", // «задаётся вопросами»
        "said", "says", "asked", "asks", "told", "tells", "wants", "wanted",
        "reported", "reports", "mentioned", "mentioned,", "thinks", "thought",
        "replied", "replies", "answered", "answers", "suggested", "suggests",
        "wondered", "wonders", "wondering", "noted", "added", "shared",
        "complained", "complains", "promised", "promises", "invited", "invites",
        "proposed", "proposes", "requested", "requests", "confirmed", "confirms",
        "is", "was", "are", "were",
    };

    /// <summary>
    /// Похоже ли слово на глагольный/предикатный хвост, прилепленный LLM к имени
    /// («заявила», «хочет», «задаётся», «said», «wants»). Морфология — только для
    /// типичных глагольных окончаний достаточной длины, чтобы не резать фамилии
    /// («Романова», «Михеин», «Иванов» не страдают).
    /// </summary>
    public static bool LooksLikeVerbTail(string word)
    {
        var w = NormWord(word);
        if (w.Length == 0) return false;
        if (VerbWords.Contains(w)) return true;
        if (IsCyrillic(w))
        {
            // прошедшее время: -л/-ла/-ло/-ли (от 5 букв: «сказал», «думал»)
            if (w.Length >= 5 && (w.EndsWith('л') || w.EndsWith("ла") || w.EndsWith("ло") || w.EndsWith("ли")))
                return true;
            // возвратные: -лся/-лась/-лись, -ется/-ётся/-ится/-ятся, -ался/-ялась и т.п.
            if (w.Length >= 6 && (w.EndsWith("лся") || w.EndsWith("лась") || w.EndsWith("лось") || w.EndsWith("лись")
                || w.EndsWith("ется") || w.EndsWith("ётся") || w.EndsWith("ится") || w.EndsWith("ятся")
                || w.EndsWith("ается") || w.EndsWith("яется")))
                return true;
            // 3-е лицо наст./буд.: -ает/-яет/-ует/-ит/-ют/-ет (от 6 букв: «говорит», «думает»)
            if (w.Length >= 6 && (w.EndsWith("ает") || w.EndsWith("яет") || w.EndsWith("ует")
                || w.EndsWith("ют") || w.EndsWith("ит") || w.EndsWith("ет")))
                return true;
            return false;
        }
        // латиница: только явный список + -ed при длине ≥6 («reported», «wondered»)
        return w.Length >= 6 && w.EndsWith("ed");
    }

    /// <summary>
    /// Отрезает глагольный/предикатный хвост имени человека.
    /// Возвращает каноническую часть (или null, если отрезать нечего/нельзя).
    /// Правила:
    /// - слова в скобках («Иван (автосервис)») не трогаем — это осмысленный квалификатор;
    /// - хвост отрезается пословно с конца, пока слово verb-like или lowercase-нечастица;
    /// - если после отрезки остаётся слово с маленькой буквы — имя не трогаем
    ///   («есения романова хочет» -&gt; «есения романова»: lowercase-имя лучше, чем хвост);
    /// - требуем хотя бы одно Capitalized-слово в остатке, иначе null.
    /// </summary>
    public static string? StripVerbTail(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var tokens = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length <= 1) return null;

        var drop = 0;
        var parenDepth = 0;
        for (var i = tokens.Length - 1; i >= 1; i--)
        {
            var t = tokens[i];
            // учитываем скобки с конца: ')' открывает, '(' закрывает
            parenDepth += t.Count(c => c == ')') - t.Count(c => c == '(');
            if (parenDepth > 0 || t.Contains('(') || t.Contains(')'))
                break; // внутри/на границе скобок хвост не режем
            var w = NormWord(t);
            var verbLike = LooksLikeVerbTail(t);
            var lower = t.Length > 0 && char.IsLower(t[0]);
            if (verbLike || (lower && w.Length >= 2 && !NameParticles.Contains(w)))
            {
                drop++;
                continue;
            }
            break;
        }
        if (drop == 0) return null;
        var kept = tokens.Length - drop;
        if (kept < 1) return null;
        var lastKept = tokens[kept - 1];
        if (lastKept.Length > 0 && char.IsLower(lastKept[0]) && !NameParticles.Contains(NormWord(lastKept)))
            return null; // имя целиком lowercase — не уверены, оставляем как есть
        // хотя бы одно слово с заглавной в остатке
        var hasCapital = false;
        for (var i = 0; i < kept; i++)
            if (tokens[i].Length > 0 && char.IsUpper(tokens[i][0])) { hasCapital = true; break; }
        if (!hasCapital) return null;
        var canonical = string.Join(' ', tokens, 0, kept);
        return canonical == name ? null : canonical;
    }

    /// <summary>Частицы/предлоги, которые могут быть внутри полного имени (de, van, von, ibn…).</summary>
    private static readonly HashSet<string> NameParticles = new(StringComparer.Ordinal)
    {
        "de", "del", "della", "di", "da", "dos", "das", "van", "von", "der", "den", "ten",
        "la", "le", "el", "al", "bin", "ibn", "mac", "mc", "san", "santa", "ter", "zu",
        "де", "дер", "ван", "фон", "ибн", "бен", "аль", "эль", "оглы", "кызы", "уулу",
        "of", "the", "and", "y", "e", "na",
    };

    /// <summary>
    /// Строгое сравнение имён для дедупа: канонические ключи равны
    /// («Есения Романова» == «Yesenia Romanova», «Ёлкин» == «Elkin»/«Yolkin»).
    /// </summary>
    public static bool SamePersonName(string? a, string? b)
    {
        var ka = NameKey(a);
        var kb = NameKey(b);
        return ka.Length > 0 && ka == kb;
    }

    /// <summary>
    /// Префиксное совпадение по словам: «Yesenia Romanova хочет» -&gt; «Yesenia Romanova».
    /// Опускает хвост-кандидата, пока его слова verb-like/lowercase-нечастицы
    /// или короче, затем сравнивает по словам через <see cref="WordEquivalent"/>.
    /// </summary>
    public static bool NamePrefixMatch(string? shortName, string? longCandidate)
    {
        var s = FoldedTokens(shortName);
        var l = FoldedTokens(longCandidate);
        if (s.Count == 0 || l.Count <= s.Count) return false;
        // хвост кандидата должен выглядеть как предикат, иначе это другой человек
        var tail = Words(longCandidate);
        var tailVerb = false;
        for (var i = s.Count; i < tail.Count; i++)
            if (LooksLikeVerbTail(tail[i])) { tailVerb = true; break; }
        if (!tailVerb) return false;
        for (var i = 0; i < s.Count; i++)
            if (!TokensEquivalent(s[i], l[i])) return false;
        return true;
    }

    private static bool TokensEquivalent(string foldedA, string foldedB)
    {
        if (foldedA == foldedB) return true;
        var min = Math.Min(foldedA.Length, foldedB.Length);
        if (min < MinStemMatch) return false;
        var i = 0;
        while (i < min && foldedA[i] == foldedB[i]) i++;
        return i >= MinStemMatch;
    }

    /// <summary>
    /// Запросные слова пользователя, которыми можно искать человека:
    /// убирает стоп-слова (<see cref="QueryText"/>) и verb-слова.
    /// </summary>
    public static List<string> PersonQueryWords(string? query)
    {
        var words = Words(query);
        var list = new List<string>(words.Count);
        foreach (var w in words)
        {
            var n = NormWord(w);
            if (n.Length < 3 || QueryText.IsStopWord(n)) continue;
            if (LooksLikeVerbTail(w) && !IsCyrillic(w)) continue;
            list.Add(w);
        }
        return list;
    }

    /// <summary>
    /// Имя человека покрыто запросом, если каждое запросное слово совпало
    /// с каким-либо словом имени (или заметок) через <see cref="WordEquivalent"/>.
    /// </summary>
    public static bool PersonMatchesWords(List<string> personTokens, List<string> queryWords)
    {
        if (personTokens.Count == 0 || queryWords.Count == 0) return false;
        var folded = new List<string>(personTokens.Count);
        foreach (var t in personTokens) folded.Add(FoldedWord(t));
        foreach (var qw in queryWords)
        {
            var fq = FoldedWord(qw);
            var hit = false;
            foreach (var ft in folded)
            {
                if (TokensEquivalent(fq, ft)) { hit = true; break; }
            }
            if (!hit) return false;
        }
        return true;
    }
}
