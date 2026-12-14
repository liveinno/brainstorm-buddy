using System.Text.Json;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>A browser ID plus one web address is navigation, not a general process launch.
/// Use the requested browser's installed executable, never a command supplied by a page.</summary>
internal static class BrowserAppNavigation
{
    private const string PreferredBrowser = "browser";
    private const string Chrome = @"Google\Chrome\Application\chrome.exe";
    private const string Firefox = @"Mozilla Firefox\firefox.exe";
    private const string Edge = @"Microsoft\Edge\Application\msedge.exe";
    private static readonly string[] PreferenceOrder = [Chrome, Firefox, Edge];

    internal static bool TryParse(JsonElement args, out string? relativeExe, out Uri? address)
    {
        relativeExe = null;
        address = null;
        if (args.ValueKind != JsonValueKind.Object) return false;
        string? id = null, url = null;
        foreach (var prop in args.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String) return false;
            if (id == null && (prop.NameEquals("app_id") || prop.NameEquals("name"))) id = prop.Value.GetString();
            else if (url == null && prop.NameEquals("args")) url = prop.Value.GetString();
            else return false;
        }
        relativeExe = id?.ToLowerInvariant() switch
        {
            "browser" or "браузер" => PreferredBrowser,
            "chrome" or "google chrome" => Chrome,
            "msedge" or "edge" or "microsoft edge" => Edge,
            "firefox" or "mozilla firefox" => Firefox,
            "brave" or "brave browser" => @"BraveSoftware\Brave-Browser\Application\brave.exe",
            "chromium" => @"Chromium\Application\chrome.exe",
            _ => null
        };
        if (relativeExe == null || string.IsNullOrEmpty(url) || url.Length > 8192) return false;
        foreach (var c in url)
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\\') return false;
        return Uri.TryCreate(url, UriKind.Absolute, out address) && address.Scheme is "http" or "https" &&
            address.Host.Length != 0 && address.UserInfo.Length == 0;
    }

    internal static string? InstalledExecutable(string relativeExe) =>
        InstalledExecutable(relativeExe, BuddyBrowserLocator.CandidateRoots(), File.Exists);

    internal static string? InstalledExecutable(string relativeExe, IReadOnlyList<string> roots, Func<string, bool> exists)
    {
        if (relativeExe == PreferredBrowser)
        {
            foreach (var candidate in PreferenceOrder)
                if (InstalledExecutable(candidate, roots, exists) is { } path) return path;
            return null;
        }
        foreach (var root in roots)
        {
            var path = Path.Combine(root, relativeExe);
            if (Path.IsPathFullyQualified(path) && exists(path)) return path;
        }
        return null;
    }
}
