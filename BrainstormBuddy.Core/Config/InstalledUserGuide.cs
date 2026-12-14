namespace BrainstormBuddy.Config;

/// <summary>Links name packaged guides, never a path supplied by a chat message.</summary>
public static class InstalledUserGuide
{
    public const string RussianLink = "buddy://guide/ru";
    public const string EnglishLink = "buddy://guide/en";

    public static string? Resolve(string installationDirectory, string? link)
    {
        var name = link switch
        {
            RussianLink => "BrainstormBuddy_User_Guide_RU.pdf",
            EnglishLink => "BrainstormBuddy_User_Guide_EN.pdf",
            _ => null,
        };
        if (name is null) return null;
        var path = Path.Combine(installationDirectory, "manuals", name);
        return File.Exists(path) ? path : null;
    }

    public static string? PreferredLink(string installationDirectory, bool english)
    {
        var first = english ? EnglishLink : RussianLink;
        var second = english ? RussianLink : EnglishLink;
        return Resolve(installationDirectory, first) != null ? first
            : Resolve(installationDirectory, second) != null ? second : null;
    }
}
