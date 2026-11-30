using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Voice.Local;

/// <summary>
/// Страж голосового ответа (BB-081): вырезает из реплик модели служебные
/// фрагменты, которые не должны звучать в TTS и записываться в журнал встречи.
/// <para>
/// Три класса утечек, наблюдавшиеся у deepseek-v4.1-flash после пустого
/// tool-результата / делегации:
/// <list type="number">
/// <item>неоттегованный англоязычный CoT и саморефлексия прямо в delta.content
///   («The user says "проверка работы суфлёра"», «But be mindful of
///   "не вызывайный цифр"», «Share-based search-results could give a number»)
///   — клиентский SSE-фильтр и <see cref="ServiceHeadFilter"/> режут только
///   явные &lt;think&gt;/DSML-теги, голый reasoning проходит;</item>
/// <item>эхо системных инструкций / capability-блока («Open meeting. Speak
///   naturally, short.», «Доступные MCP-серверы: нет.») — модель дословно
///   озвучивает куски system-сообщения;</item>
/// <item>строки служебного контекста follow-up («Подсказка для голосового
///   ответа: …», «[Фоновое поручение завершено: …]»).</item>
/// </list>
/// Проверки двухуровневые: статические маркеры саморефлексии (без контекста)
/// и эхо-детектор по тексту системных инструкций сессии
/// (<see cref="SetInstructionContext"/>): нормализованная подстрока и
/// шинглы из 4 слов. Легитимные короткие ответы и цитаты не страдают —
/// срабатывают только явные мета-фразы или почти дословная инструкция.
/// </para>
/// </summary>
internal sealed class VoiceReplyGuard
{
    // Нормализованный фрагмент такой длины, найденный внутри инструкций, —
    // почти наверняка дословная цитата (короче — слишком частые ложные
    // совпадения на бытовых словосочетаниях).
    private const int MinEchoChars = 20;
    // Шингл инструкций: фрагмент с 4-граммой слов, встречающейся в system-
    // сообщении, считается эхом («speak naturally, short», «результаты
    // инструментов проанализируй и…»).
    private const int ShingleWords = 4;
    // Минимальная длина слова в 2-грамме-шингле: короткие цитаты инструкций
    // («open meeting», «speak naturally») — пары со стоп-словами не индексируем.
    private const int MinPairWordLen = 4;

    private string _instructionsNorm = string.Empty;
    private HashSet<string> _shingles = new(StringComparer.Ordinal);
    private HashSet<string> _shinglePairs = new(StringComparer.Ordinal);
    /// <summary>
    /// Задаёт контекст эхо-детекции: текст system-сообщения сессии
    /// (инструкции + capability-блок + правило подачи tool-результатов).
    /// Контекстные заметки SendTextContextAsync (стартовая память, факты)
    /// сюда НЕ входят — их легитимное цитирование («в памяти записано…»)
    /// не должно гаситься. Null/пусто — эхо-уровень выключен, работают
    /// только статические маркеры.
    /// </summary>
    public void SetInstructionContext(string? text)
    {
        _instructionsNorm = string.Empty;
        _shingles = new HashSet<string>(StringComparer.Ordinal);
        _shinglePairs = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
            return;

        _instructionsNorm = Normalize(text!);
        var words = _instructionsNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + ShingleWords <= words.Length; i++)
            _shingles.Add(string.Join(' ', words, i, ShingleWords));
        // 2-граммы из «длинных» слов (≥4 символов каждое): короткие цитаты
        // инструкций («Open meeting», «Speak naturally»), которые не дотягивают
        // до MinEchoChars и 4-шингла. Пары со стоп-словами («в», «и», «to»)
        // не индексируем — иначе ложные срабатывания на бытовых фразах.
        for (var i = 0; i + 2 <= words.Length; i++)
            if (words[i].Length >= MinPairWordLen && words[i + 1].Length >= MinPairWordLen)
                _shinglePairs.Add(words[i] + ' ' + words[i + 1]);
    }

    /// <summary>
    /// true — фрагмент является служебным мусором (CoT/саморефлексия/эхо
    /// инструкций/строка служебного контекста) и не должен ни звучать, ни
    /// сохраняться. Решение по одному фрагменту (предложению/строке).
    /// </summary>
    public bool IsServiceFragment(string? fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment))
            return true;
        var f = fragment.Trim();
        if (f.Length == 0)
            return true;

        // Маркер молчания, протёкший в текст, — служебный по определению.
        if (BrainstormBuddy.Ai.LlmAnswerSanitizer.IsSilentMarkerAnswer(f))
            return true;

        // 1) Статические мета-маркеры саморефлексии — не требуют контекста.
        if (IsServiceFragmentStatic(f))
            return true;

        // 2) Эхо системных инструкций.
        if (_instructionsNorm.Length > 0)
        {
            var norm = Normalize(f);
            if (norm.Length >= MinEchoChars && _instructionsNorm.Contains(norm, StringComparison.Ordinal))
                return true;
            var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= ShingleWords)
            {
                for (var i = 0; i + ShingleWords <= words.Length; i++)
                    if (_shingles.Contains(string.Join(' ', words, i, ShingleWords)))
                        return true;
            }
            // Короткое эхо из «длинных» слов: «open meeting», «speak naturally» —
            // любая индексированная 2-грамма внутри фрагмента = цитата инструкций.
            for (var i = 0; i + 2 <= words.Length; i++)
                if (words[i].Length >= MinPairWordLen && words[i + 1].Length >= MinPairWordLen &&
                    _shinglePairs.Contains(words[i] + ' ' + words[i + 1]))
                    return true;
        }
        return false;
    }
    /// <summary>
    /// Статический скраб без сессионного контекста инструкций (озвученный бриф
    /// delegate_to_main_llm — там эхо-уровня нет, хватает мета-маркеров).
    /// null — остался только служебный шум.
    /// </summary>
    public static string? ScrubStatic(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var sb = new StringBuilder(text!.Length);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;
            var kept = new StringBuilder(line.Length);
            foreach (var sentence in s_sentenceSplit.Split(line))
            {
                var s = sentence.Trim();
                if (s.Length == 0 || IsServiceFragmentStatic(s))
                    continue;
                if (kept.Length > 0)
                    kept.Append(' ');
                kept.Append(s);
            }
            if (kept.Length == 0)
                continue;
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(kept);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// Статическая проверка фрагмента без контекста инструкций — общая с
    /// <see cref="IsServiceFragment"/> логика мета-маркеров. Используется
    /// там, где сессионного контекста нет (озвученный бриф delegate_to_main_llm).
    /// </summary>
    public static bool IsServiceFragmentStatic(string fragment)
    {
        return s_metaStrong.IsMatch(fragment)
            || s_metaLeadEn.IsMatch(fragment)
            || s_metaLeadEnConnective.IsMatch(fragment)
            || s_serviceLineRu.IsMatch(fragment)
            || s_imperativeRu.IsMatch(fragment);
    }

    /// <summary>
    /// Убирает служебные фрагменты из целого ответа: разбивает на строки,
    /// внутри строки — на предложения, выбрасывает мусорные, собирает обратно
    /// (структура абзацев сохраняется). Ничего не осталось — null: вызывающий
    /// трактует это как «модель выдала только служебный шум» (пустой ответ).
    /// </summary>
    public string? Scrub(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return null;

        var sb = new StringBuilder(reply!.Length);
        foreach (var rawLine in reply.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            var kept = new StringBuilder(line.Length);
            foreach (var sentence in s_sentenceSplit.Split(line))
            {
                var s = sentence.Trim();
                if (s.Length == 0 || IsServiceFragment(s))
                    continue;
                if (kept.Length > 0)
                    kept.Append(' ');
                kept.Append(s);
            }
            if (kept.Length == 0)
                continue;
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(kept);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// Тот же скраб для фразы, уходящей в TTS: фразы чанкера могут быть
    /// многострочными и не заканчиваться точкой — режем и по переводам
    /// строк, и по предложениям. null — фразу не озвучиваем.
    /// </summary>
    public string? ScrubForSpeech(string? phrase) => Scrub(phrase);

    // ---------------- regex-маркеры ----------------

    // Однозначные англоязычные служебные слова в любой позиции фрагмента:
    // «my instructions say», «the system message says», «small talk»,
    // «direct-address rule», «peek_meeting_state», «be mindful».
    private static readonly Regex s_metaStrong = new(
        @"\b(?:my instructions|the system (?:message|prompt|instructions?|level)|system[- ]level|" +
        @"instructions say|prompt says|be mindful|direct[- ]address|address (?:rule|requirement)|" +
        @"no preamble|small[ -]talk|silent mode|search[ -](?:queries|results)|peek_meeting_state|" +
        @"tool[ -](?:calls?|results?|output))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Английская саморефлексия/CoT в начале фразы (со стандартными вводками
    // «Okay,», «Hmm,», «So,», «Wait,» — сами по себе вводки не режем).
    private static readonly Regex s_metaLeadEn = new(
        @"^[\s\p{P}]*(?:(?:okay|ok|hmm+|so|well|now|wait)\b[\s,—–-]*)*" +
        @"(?:let me|i need to|i should|i'?ll\b|i will|we need to|the user (?:says|said|wants|asked|explicitly)|" +
        @"that'?s (?:a|not) |it seems|looks like|there'?s a|but be|the model|i (?:can|could|will|would|'ll) (?:try|answer|reply))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // «But/However/Though + служебное слово» — «But the user explicitly
    // says», «However, the instructions require». Служебные слова только
    // английские — русский ответ так не начинается.
    private static readonly Regex s_metaLeadEnConnective = new(
        @"^[\s\p{P}]*(?:but|however|though|yet|still)\b[^.!?\n]*?" +
        @"\b(?:user|instructions?|rule|requirement|query|queries|search|results?|mindful|preamble|" +
        @"system|prompt|silent|silence|speaker|direct[ -]address|explicitly)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Русские строки служебного контекста/эха capability-блока.
    private static readonly Regex s_serviceLineRu = new(
        @"^\s*(?:доступные\s+(?:mcp|мср|инструменты|серверы)|результаты\s+инструмент|" +
        @"подсказка\s+для\s+голосового|\[?\s*фоновое\s+поручение|инструменты\s+buddy/)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Императивная самоинструкция по-русски: глагол приказа + голосовой
    // модификатор («Отвечай на него напрямую», «Говори кратко»). Голый
    // императив не режем — «скажи ему завтра» легитимный совет.
    private static readonly Regex s_imperativeRu = new(
        @"^[\s\p{P}]*(?:не\s+)?(?:отвечай|говори|называй|добавь|задай|сократи|оставь|делай|пиши)\b" +
        @"[^.!?\n]*?\b(?:напрямую|кратко|коротко|одной строкой|одной фразой|без прелюдий|без лишнего|пользователю|собеседнику)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Граница предложения: пробел после . ! ? … или после «...»; переводы
    // строк уже сняты построчным разбором.
    private static readonly Regex s_sentenceSplit = new(
        @"(?<=[.!?…])\s+|(?<=\.\.\.)\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex s_normalize = new(
        @"[^\p{L}\p{N}]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string Normalize(string s) =>
        s_normalize.Replace(s.ToLowerInvariant(), " ").Trim();
}
