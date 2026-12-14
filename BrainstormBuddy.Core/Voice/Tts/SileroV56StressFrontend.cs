using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TorchSharp;
using Tensor = TorchSharp.torch.Tensor;
using Graph = TorchSharp.torch.jit.ScriptModule;

namespace BrainstormBuddy.Voice.Tts;

// Frontend for the pinned Silero Team model (CC BY-NC-SA 4.0).
// Both stress predictions use the original graphs; no package code is executed.
internal sealed class SileroV56StressFrontend
{
    private const string Vowels = "аоуыэиеяёю";
    private const string AccentAlphabet = "абвгдеёжзийклмнопрстуфхцчшщъыьэюя";
    private static readonly Regex CyrillicWord = Rx(@"[а-яё+]+", RegexOptions.IgnoreCase);
    private static readonly Regex Separators = Rx(@"([\s.,!?;:<>=()/\\]+)");
    private static readonly Regex NonCyrillic = Rx("[^а-яё]");
    private readonly Graph _accent, _homo;
    private readonly Dictionary<string, int[]> _exceptions;
    private readonly Dictionary<string, string[]> _homographs;
    private readonly Dictionary<string, Regex> _phrases;
    private readonly Dictionary<string, int> _vocab;
    private readonly HashSet<string> _neverSplit;
    private readonly int _unk, _cls, _sep, _pad, _mark1, _mark2, _window, _maxChars;
    private readonly bool _splitCjk;

    public SileroV56StressFrontend(Graph accent, Graph homo, string metadata)
    {
        _accent = accent;
        _homo = homo;
        using var json = JsonDocument.Parse(File.ReadAllBytes(metadata));
        var hd = json.RootElement.GetProperty("homo");
        var ad = json.RootElement.GetProperty("accent");
        var td = json.RootElement.GetProperty("tok");
        _exceptions = ad.GetProperty("exceptions").Deserialize<Dictionary<string, int[]>>()!;
        _homographs = hd.GetProperty("homodict").Deserialize<Dictionary<string, string[]>>()!;
        _phrases = hd.GetProperty("compiled_phrases").EnumerateObject().ToDictionary(
            item => item.Name,
            item => ReadPhrase(item.Value), StringComparer.Ordinal);
        _window = hd.GetProperty("window_size").GetInt32() / 2;
        _vocab = td.GetProperty("vocab").Deserialize<Dictionary<string, int>>()!;
        _neverSplit = td.GetProperty("never_split").GetProperty("args")[0].Deserialize<HashSet<string>>()!;
        _maxChars = td.GetProperty("wordpiece_tokenizer").GetProperty("state").GetProperty("max_input_chars_per_word").GetInt32();
        _splitCjk = td.GetProperty("tokenize_chinese_chars").GetBoolean();
        (_unk, _cls, _sep, _pad, _mark1, _mark2) = (GetId("unk"), GetId("cls"), GetId("sep"), GetId("pad"),
            td.GetProperty("homo_start_id").GetInt32(), td.GetProperty("homo_end_id").GetInt32());
        int GetId(string name) => td.GetProperty($"{name}_token_id").GetInt32();
    }

    public string Apply(string text)
    {
        var resolved = ResolveHomographs(text);
        var stressed = ResolveAccent(resolved);
        return stressed;
    }

    private string ResolveHomographs(string text)
    {
        var matches = new List<HomoMatch>();
        foreach (Match match in CyrillicWord.Matches(text))
        {
            var word = match.Value.ToLowerInvariant();
            if (!_homographs.ContainsKey(word) && !_phrases.ContainsKey(word)) continue;
            var head = CleanContext(text[..match.Index], true);
            var tail = CleanContext(text[(match.Index + match.Length)..], false);
            var marked = $"{head[Math.Max(head.Length - _window, 0)..]} [HOMO] {word} [/HOMO] {tail[..Math.Min(tail.Length, _window)]}".Trim();
            var phrase = _phrases.TryGetValue(word, out var regex) ? regex.Match(marked) : null;
            if (phrase is { Success: true })
            {
                var variant = regex!.GetGroupNames().Skip(1).First(name => phrase.Groups[name].Success);
                var stress = variant.AsSpan().IndexOfAny("АОУЫЭИЕЯЁЮ");
                if (stress < 0) throw new InvalidDataException("Serialized phrase label has no stress.");
                variant = variant.ToLowerInvariant().Insert(stress, "+");
                matches.Add(new HomoMatch(match, variant, null));
            }
            else if (_homographs.ContainsKey(word))
            {
                var tokens = Encode(marked);
                matches.Add(new HomoMatch(match, null, tokens));
            }
        }
        if (matches.Count == 0) return text;

        var neural = matches.Where(m => m.Tokens is not null).ToArray();
        float[] logits = [];
        if (neural.Length != 0)
        {
            using var scope = torch.NewDisposeScope();
            var width = neural.Max(m => m.Tokens!.Length);
            var flat = new long[neural.Length * width];
            Array.Fill(flat, _pad);
            var starts = new long[neural.Length];
            var ends = new long[neural.Length];
            for (var i = 0; i < neural.Length; ++i)
            {
                var tokenIds = neural[i].Tokens!;
                tokenIds.CopyTo(flat, i * width);
                starts[i] = Array.IndexOf(tokenIds, (long)_mark1);
                ends[i] = Array.IndexOf(tokenIds, (long)_mark2);
                if (starts[i] < 0 || ends[i] <= starts[i] + 1)
                    throw new InvalidDataException("BERT WordPiece lost homograph markers.");
            }
            logits = _homo.invoke<Tensor>("forward", torch.tensor(flat).reshape(neural.Length, width),
                torch.tensor(starts), torch.tensor(ends)).contiguous().data<float>().ToArray();
            if (logits.Length != neural.Length || logits.Any(x => !float.IsFinite(x)))
                throw new InvalidDataException("Unexpected homograph logits.");
        }

        var result = new StringBuilder(text.Length + matches.Count);
        var last = 0;
        var j = 0;
        foreach (var (match, replacement, tokens) in matches)
        {
            var raw = match.Value;
            var key = raw.ToLowerInvariant();
            var variant = replacement;
            if (tokens is not null)
            {
                var labels = _homographs[key];
                Array.Sort(labels, StringComparer.Ordinal);
                var logit = logits[j++];
                variant = labels[logit > 0 ? 1 : 0];
            }
            var plus = variant!.IndexOf('+');
            var letters = variant.Replace("+", "", StringComparison.Ordinal);
            if (plus < 0 || letters.Length != raw.Length) throw new InvalidDataException("Invalid homograph label.");
            result.Append(text.AsSpan(last, match.Index - last));
            for (int i = 0; i < raw.Length; i++)
            {
                if (i == plus) result.Append('+');
                result.Append(char.IsLower(raw[i]) ? letters[i] : char.ToUpperInvariant(letters[i]));
            }
            last = match.Index + match.Length;
        }
        return result.Append(text.AsSpan(last)).ToString();
    }

    private static Regex ReadPhrase(JsonElement value)
    {
        var args = value.GetProperty("args");
        if (value.GetProperty("global").GetProperty("name").GetString() != "re._compile" || args[1].GetInt32() != 34)
            throw new InvalidDataException("Unexpected packaged phrase pattern.");
        return Rx(args[0].GetString()!.Replace("(?P<", "(?<", StringComparison.Ordinal), RegexOptions.IgnoreCase);
    }

    private static string CleanContext(string text, bool head)
    {
        var s = Regex.Replace(text, @"[^a-zA-Zа-яА-ЯёЁ0-9\s.!?,\-]", "");
        s = Regex.Replace(s, @"\s+", " ");
        s = Regex.Replace(s, "-{2,}", " - ");
        s = Regex.Replace(s, @"([.!?])\1+", "$1");
        s = Regex.Replace(s, ",{2,}", ",");
        s = Regex.Replace(s, @"\s+([.,!?])", "$1");
        s = Regex.Replace(s, @"([.!?])\1+", "$1");
        s = Regex.Replace(s, ",{2,}", ",");
        s = Regex.Replace(s, @"([.,!?])(?=\S)", "$1 ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (head) s = s.TrimStart(' ', '.', ',', '!', '?', '-');
        if (s.Length == 0) return s;
        s = (head ? char.ToUpperInvariant(s[0]) : s[0]) + s[1..].ToLowerInvariant();
        return !head && !".!?".Contains(s[^1]) ? s + '.' : s;
    }

    private long[] Encode(string marked)
    {
        var cleaned = new StringBuilder(marked.Length);
        foreach (var r in marked.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(r);
            if (r.Value is '\t' or '\n' or '\r' || category == UnicodeCategory.SpaceSeparator) cleaned.Append(' ');
            else if (r.Value == 0xfffd || category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            else if (_splitCjk && IsCjk(r.Value)) cleaned.Append(' ').Append(r.ToString()).Append(' ');
            else cleaned.Append(r.ToString());
        }
        List<long> ids = [_cls];
        foreach (var word in Regex.Split(cleaned.ToString().Trim(), @"\s+"))
        {
            if (_neverSplit.Contains(word)) { ids.Add(_vocab[word]); continue; }
            var run = new StringBuilder();
            foreach (var r in word.EnumerateRunes())
            {
                if (IsPunctuation(r))
                {
                    AddWordPieces(run.ToString(), ids);
                    run.Clear();
                    AddWordPieces(r.ToString(), ids);
                }
                else run.Append(r.ToString());
            }
            AddWordPieces(run.ToString(), ids);
        }
        ids.Add(_sep);
        return [.. ids];
    }

    private void AddWordPieces(string text, List<long> ids)
    {
        // Input was filtered to the pinned BMP alphabet before tokenization.
        if (text.Length > _maxChars) { ids.Add(_unk); return; }
        var first = ids.Count;
        for (var start = 0; start < text.Length;)
        {
            var end = text.Length;
            for (; end > start; --end)
            {
                var candidate = start == 0 ? text[..end] : string.Concat("##", text.AsSpan(start, end - start));
                if (_vocab.TryGetValue(candidate, out var id)) { ids.Add(id); break; }
            }
            if (end == start)
            {
                ids.RemoveRange(first, ids.Count - first);
                ids.Add(_unk);
                return;
            }
            start = end;
        }
    }

    private string ResolveAccent(string text)
    {
        var parts = Separators.Split(text).SelectMany(word => {
            var splits = word.Split('-');
            return splits.Select((piece, i) => (Raw: i == splits.Length - 1 ? piece : piece + '-',
                Use: !(splits.Length > 1 && i == splits.Length - 1 && piece == "то")));
        }).ToArray();
        var clean = parts.Select(p => NonCyrillic.Replace(p.Raw.ToLowerInvariant(), "")).ToArray();
        var chars = clean.SelectMany(s => s.Select(c => (long)AccentAlphabet.IndexOf(c))).ToArray();
        using var scope = torch.NewDisposeScope();
        var (stressLogits, yoLogits) = _accent.invoke<(Tensor, Tensor)>("buddy_logits", torch.tensor(chars),
            torch.tensor(clean.Select(s => (long)s.Length).ToArray()));
        var stressProb = stressLogits.softmax(1);
        var yoProb = yoLogits.softmax(1);
        var stresses = stressProb.argmax(1).data<long>().ToArray();
        var yos = yoProb.argmax(1).data<long>().ToArray();
        var stressesProb = stressProb.gather(1, torch.tensor(stresses).unsqueeze(1)).data<float>().ToArray();
        var yosProb = yoProb.gather(1, torch.tensor(yos).unsqueeze(1)).data<float>().ToArray();
        if (stresses.Length != parts.Length || yos.Length != parts.Length || stressesProb.Any(x => !float.IsFinite(x)) || yosProb.Any(x => !float.IsFinite(x)))
            throw new InvalidDataException("Unexpected accent logits.");
        var result = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var (raw, use) = parts[i];
            if (use && clean[i].Length != 0)
                raw = PlaceAccent(raw, clean[i], checked((int)stresses[i]), checked((int)yos[i]), stressesProb[i] > 0.5f, yosProb[i] > 0.5f);
            result.Append(raw);
        }
        return result.ToString();
    }

    private string PlaceAccent(string word, string clean, int stress, int yo, bool setStress, bool setYo)
    {
        var lower = word.ToLowerInvariant();
        var haveStress = lower.Contains('+');
        if (lower.Contains('ё')) return haveStress ? word : word.Replace("ё", "+ё").Replace("Ё", "+Ё");
        if (_exceptions.TryGetValue(clean, out var exc))
        {
            if (haveStress)
            {
                if (exc[1] < 0 || exc[1] + 1 >= word.Length || word[exc[1] + 1] != '+') return word;
                var marks = Positions(word, '+');
                word = PutYo(word.Replace("+", ""), exc[1]);
                foreach (var p in marks) word = word.Insert(p, "+");
                return word;
            }
            return (exc[1] >= 0 ? PutYo(word, exc[1]) : word).Insert(exc[0], "+");
        }
        var vowels = Enumerable.Range(0, lower.Length).Where(i => Vowels.Contains(lower[i])).ToArray();
        if (vowels.Length == 0) return word;
        var stressPositions = (haveStress ? lower.Split('+').Select(s => s.Count(Vowels.Contains)) : [stress])
            .Where(s => s >= 0 && s < vowels.Length).Select(s => vowels[s]).ToArray();
        var es = Positions(lower, 'е');
        if (setYo && yo > 0 && yo <= es.Length && stressPositions.Contains(es[yo - 1])) word = PutYo(word, es[yo - 1]);
        if (haveStress) return word;
        if (vowels.Length == 1) return word.Insert(vowels[0], "+");
        if (setStress && stressPositions.Length != 0) return word.Insert(stressPositions[0], "+");
        return word;
    }

    private static int[] Positions(string text, char c) => Enumerable.Range(0, text.Length).Where(i => text[i] == c).ToArray();
    private static string PutYo(string word, int p) => word[..p] + (char.IsLower(word[p]) ? 'ё' : 'Ё') + word[(p + 1)..];
    private static Regex Rx(string s, RegexOptions o = RegexOptions.None) => new(s, RegexOptions.CultureInvariant | o, TimeSpan.FromMilliseconds(150));
    private static bool IsCjk(int cp) => cp is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF) or
        (>= 0x20000 and <= 0x2A6DF) or (>= 0x2A700 and <= 0x2B73F) or (>= 0x2B740 and <= 0x2B81F) or
        (>= 0x2B820 and <= 0x2CEAF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x2F800 and <= 0x2FA1F);
    private static bool IsPunctuation(Rune r) => r.Value is (>= 33 and <= 47) or (>= 58 and <= 64) or (>= 91 and <= 96) or (>= 123 and <= 126) ||
        Rune.GetUnicodeCategory(r) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or
            UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation;
    private sealed record HomoMatch(Match Match, string? Replacement, long[]? Tokens);
}
