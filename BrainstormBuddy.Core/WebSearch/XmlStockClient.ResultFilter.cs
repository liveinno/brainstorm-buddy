using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockClient
{
    private sealed class ResultFilter
    {
        private const RegexOptions Scan = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        private const string Redacted = "[redacted]";
        private static readonly Regex ApiUri = new(@"(?:https?://)?(?:www\.)?xmlstock\.com\.?(:\d+)?/(?:google|yandexlive|yandex|wordstat)/(?:xml|json|html)(?:[/?#][^\s<>""']*)?", Scan);
        private static readonly Regex AuthArg = new(@"(?<name>(?:[?&;\s]|^)(?:user|key)=)[^\s<>&;""']+", Scan);
        private static readonly Regex HtmlBlocks = new(@"<script\b[^>]*>[\s\S]*?</script\s*>|<style\b[^>]*>[\s\S]*?</style\s*>", Scan);
        private static readonly Regex Tags = new(@"<[^<>]+>", Scan);
        private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".webp", ".svg", ".bmp", ".avif", ".ico", ".heic",
            ".tif", ".tiff", ".mp4", ".m4v", ".webm", ".mov", ".avi", ".m3u8", ".mpg", ".mpeg"
        };
        private readonly string[] _tokens;

        public ResultFilter(XmlStockCredentials credentials)
        {
            _tokens = new[] { credentials.User, credentials.Key, Uri.EscapeDataString(credentials.User),
                Uri.EscapeDataString(credentials.Key), WebUtility.UrlEncode(credentials.User), WebUtility.UrlEncode(credentials.Key) }
                .Distinct(StringComparer.Ordinal).OrderByDescending(token => token.Length).ToArray();
        }

        public bool Protects(string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            var decoded = value.Contains('%') ? Uri.UnescapeDataString(value) : value;
            return ContainsCredential(value) || ContainsCredential(decoded) || ApiUri.IsMatch(decoded) && AuthArg.IsMatch(decoded);
        }

        public bool Truncated { get; private set; }

        public bool ContainsCredential(string value)
        {
            foreach (var token in _tokens)
                if (Find(value, token, 0) >= 0) return true;
            return false;
        }

        public string? Url(string? value, bool pageOnly = false)
        {
            if (value is null || value.Length > MaxUrlLength) return null;
            var trimmed = value.Trim();
            var uri = ParsePublicUrl(trimmed);
            if (uri is null || HasAuthenticationQuery(uri)) return null;
            var decoded = Uri.UnescapeDataString(uri.AbsoluteUri);
            if (ApiUri.IsMatch(decoded) || AuthArg.IsMatch(decoded) || ContainsCredential(decoded) || ContainsCredential(trimmed)) return null;
            if (pageOnly && MediaExtensions.Contains(Path.GetExtension(Uri.UnescapeDataString(uri.AbsolutePath)))) return null;
            return uri.AbsoluteUri;
        }

        public string Text(string? value, int limit)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var plain = WebUtility.HtmlDecode(value) ?? value;
            plain = NormalizeText(Tags.Replace(HtmlBlocks.Replace(plain, " "), ""));
            plain = ApiUri.Replace(plain, Redacted);
            plain = AuthArg.Replace(plain, "${name}" + Redacted);
            foreach (var token in _tokens)
            {
                var index = Find(plain, token, 0);
                if (index < 0) continue;
                var cleaned = new StringBuilder(plain.Length);
                var start = 0;
                do
                {
                    cleaned.Append(plain, start, index - start).Append(Redacted);
                    start = index + token.Length;
                    index = Find(plain, token, start);
                } while (index >= 0);
                cleaned.Append(plain, start, plain.Length - start);
                plain = cleaned.ToString();
            }

            if (plain.Length <= limit) return plain;
            Truncated = true;
            if (char.IsHighSurrogate(plain[limit - 1])) limit--;
            return plain[..limit].TrimEnd();
        }

        private static string NormalizeText(string text)
        {
            var readable = new StringBuilder(text.Length);
            var space = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c)) { space = readable.Length != 0; continue; }
                if (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format || c is '<' or '>')
                    continue;
                if (space) readable.Append(' ');
                space = false;
                readable.Append(c);
            }
            return readable.ToString();
        }

        private static int Find(string value, string secret, int start)
        {
            // Short IDs may occur coincidentally inside another word. Match them only as full tokens.
            for (var i = value.IndexOf(secret, start, StringComparison.Ordinal); i >= 0;
                i = value.IndexOf(secret, i + secret.Length, StringComparison.Ordinal))
            {
                var end = i + secret.Length;
                if (secret.Length >= 8 || (i == 0 || !TokenChar(value[i - 1])) &&
                    (end == value.Length || !TokenChar(value[end]))) return i;
            }
            return -1;
        }

        private static bool TokenChar(char value) => char.IsLetterOrDigit(value) || value is '_' or '-';
    }
}
