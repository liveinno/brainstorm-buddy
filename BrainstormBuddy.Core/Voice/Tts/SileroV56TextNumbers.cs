using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.Voice.Tts;

// Buddy's normalization: digits are not in the v5.6 acoustic alphabet. Recognize
// dates and RUB amounts first; read other (including malformed) numbers literally.
internal static class SileroV56TextNumbers
{
    private static readonly Regex Numbers = new(
        @"(?<date>(?<![\p{L}\d.,])[0-9]{1,2}\.[0-9]{1,2}\.[0-9]{4}(?![\p{L}\d]|[.,]\d))|" +
        @"(?<minus>(?<![\w.,])[-−])?(?<whole>[0-9]{1,3}(?:[ \u00a0\u202f][0-9]{3})+(?!\d)|\d+)(?<tail>(?:[.,]\d+)*)(?<rubles>[ \t\u00a0\u202f]*₽)?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly string[] DateFormats = ["d.M.yyyy", "dd.M.yyyy", "d.MM.yyyy", "dd.MM.yyyy"];
    private static readonly string[] Units = "ноль один два три четыре пять шесть семь восемь девять десять одиннадцать двенадцать тринадцать четырнадцать пятнадцать шестнадцать семнадцать восемнадцать девятнадцать".Split(' ');
    private static readonly string[] Tens = "_ _ двадцать тридцать сорок пятьдесят шестьдесят семьдесят восемьдесят девяносто".Split(' ');
    private static readonly string[] Hundreds = "_ сто двести триста четыреста пятьсот шестьсот семьсот восемьсот девятьсот".Split(' ');
    private static readonly string[] Months = "_ января февраля марта апреля мая июня июля августа сентября октября ноября декабря".Split(' ');
    private static readonly string[] Ordinals = "нулевой первый второй третий четвёртый пятый шестой седьмой восьмой девятый десятый одиннадцатый двенадцатый тринадцатый четырнадцатый пятнадцатый шестнадцатый семнадцатый восемнадцатый девятнадцатый двадцатый".Split(' ');
    private static readonly string[] OrdinalTens = "_ _ двадцатый тридцатый сороковой пятидесятый шестидесятый семидесятый восьмидесятый девяностый".Split(' ');
    private static readonly string[] OrdinalHundreds = "_ сотый двухсотый трёхсотый четырёхсотый пятисотый шестисотый семисотый восьмисотый девятисотый".Split(' ');
    private static readonly string[] OrdinalThousands = "_ тысячный двухтысячный трёхтысячный четырёхтысячный пятитысячный шеститысячный семитысячный восьмитысячный девятитысячный".Split(' ');

    internal static string Expand(string text) => Numbers.Replace(text, match =>
    {
        string spoken;
        if (match.Groups["date"].Success)
        {
            spoken = DateOnly.TryParseExact(match.ValueSpan, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)
                ? $"{InflectOrdinal(Ordinal(date.Day), day: true)} {Months[date.Month]} {InflectOrdinal(Ordinal(date.Year), day: false)} года"
                : ReadNumber(match.ValueSpan, fractionDigits: false);
        }
        else
        {
            var whole = match.Groups["whole"].ValueSpan;
            var tail = match.Groups["tail"].ValueSpan;
            var isAmount = match.Groups["rubles"].Success;
            if (isAmount && TryCardinal(whole, out var rubles) &&
                (tail.IsEmpty || (tail[0] == ',' && tail.Length is 2 or 3 && TryCardinal(tail[1..], out _))))
            {
                spoken = $"{Cardinal(rubles)} {Noun(rubles, "рубль", "рубля", "рублей")}";
                if (!tail.IsEmpty)
                {
                    TryCardinal(tail[1..], out var kopecks);
                    if (tail.Length == 2) kopecks *= 10;
                    spoken += $" {Cardinal(kopecks, female: true)} {Noun(kopecks, "копейка", "копейки", "копеек")}";
                }
            }
            else
            {
                var compound = text.AsSpan(match.Groups["whole"].Index, whole.Length + tail.Length);
                spoken = ReadNumber(compound, fractionDigits: tail.Length > 0 && tail[0] == ',');
                if (isAmount) spoken += " рублей";
            }
            if (match.Groups["minus"].Success) spoken = "минус " + spoken;
        }

        // In identifiers or attached units, keep the expanded words distinct.
        if (match.Index > 0 && char.IsLetter(text[match.Index - 1])) spoken = " " + spoken;
        var end = match.Index + match.Length;
        if (end < text.Length && char.IsLetter(text[end])) spoken += " ";
        return spoken;
    });

    private static string ReadNumber(ReadOnlySpan<char> text, bool fractionDigits)
    {
        var spoken = new StringBuilder();
        while (!text.IsEmpty)
        {
            var separator = text.IndexOfAny('.', ',');
            var part = separator < 0 ? text : text[..separator];
            if (!fractionDigits && (part.Length == 1 || part[0] != '0') && TryCardinal(part, out var n))
                spoken.Append(Cardinal(n));
            else
            {
                var first = true;
                foreach (var ch in part)
                {
                    if (!char.IsDigit(ch)) continue;
                    if (!first) spoken.Append(' ');
                    first = false;
                    spoken.Append(Units[CharUnicodeInfo.GetDecimalDigitValue(ch)]);
                }
            }
            if (separator < 0) break;
            spoken.Append(text[separator] == '.' ? " точка " : " запятая ");
            fractionDigits = text[separator] == ',';
            text = text[(separator + 1)..];
        }
        return spoken.ToString();
    }

    private static bool TryCardinal(ReadOnlySpan<char> text, out int n)
    {
        n = 0;
        var digits = 0;
        foreach (var ch in text)
        {
            if (ch is ' ' or '\u00a0' or '\u202f') continue;
            if (!char.IsDigit(ch) || ++digits > 9) return false;
            n = 10 * n + CharUnicodeInfo.GetDecimalDigitValue(ch);
        }
        return digits > 0;
    }

    private static string Noun(int n, string one, string few, string many) => n % 100 is >= 11 and <= 14 ? many :
        (n % 10) switch { 1 => one, 2 or 3 or 4 => few, _ => many };

    private static string Cardinal(int n, bool female = false)
    {
        if (n == 0) return Units[0];
        var parts = new List<string>();
        AddGroup(parts, n / 1000000, false, "миллион", "миллиона", "миллионов");
        AddGroup(parts, n / 1000 % 1000, true, "тысяча", "тысячи", "тысяч");
        AddGroup(parts, n % 1000, female);
        return string.Join(' ', parts);
    }

    private static void AddGroup(List<string> parts, int n, bool female, string? noun1 = null, string? noun2 = null, string? noun5 = null)
    {
        if (n == 0) return;
        if (n / 100 != 0) parts.Add(Hundreds[n / 100]);
        var remainder = n % 100;
        if (remainder >= 20) { parts.Add(Tens[remainder / 10]); remainder %= 10; }
        if (remainder != 0) parts.Add(female ? remainder switch { 1 => "одна", 2 => "две", _ => Units[remainder] } : Units[remainder]);
        if (noun1 is not null) parts.Add(Noun(n, noun1, noun2!, noun5!));
    }

    private static string Ordinal(int n)
    {
        if (n <= 20) return Ordinals[n];
        if (n % 1000 == 0) return OrdinalThousands[n / 1000];
        if (n % 100 == 0) return Prefix(n, 1000) + OrdinalHundreds[n / 100 % 10];
        if (n % 100 <= 20) return Prefix(n, 100) + Ordinals[n % 100];
        if (n % 10 == 0) return Prefix(n, 100) + OrdinalTens[n / 10 % 10];
        return Prefix(n, 10) + Ordinals[n % 10];
    }

    private static string Prefix(int n, int unit) => n / unit == 0 ? "" : Cardinal(n - n % unit) + " ";
    private static string InflectOrdinal(string ordinal, bool day) => ordinal.EndsWith("третий", StringComparison.Ordinal)
        ? ordinal[..^2] + (day ? "ье" : "ьего")
        : ordinal[..^2] + (day ? "ое" : "ого");
}
