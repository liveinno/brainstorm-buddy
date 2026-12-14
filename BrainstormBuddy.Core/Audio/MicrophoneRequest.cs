using System.Text.RegularExpressions;

namespace BrainstormBuddy.Audio;

/// <summary>Distinguish a direct request from interview context without calling a model.
/// This chooses the chat route only. It never grants tool permissions.</summary>
public static partial class MicrophoneRequest
{
    public static bool IsDirect(string? source, string? text) =>
        source == "mic" && text is { Length: > 0 } && DirectLead().IsMatch(text);

    // Only match a leading address or imperative, not quoted text, negation or a verb
    // embedded in a report ("он попросил создать файл"). STT punctuation is optional.
    [GeneratedRegex(@"^\s*(?:(?:пожалуйста|please)[\s,:—-]+)?(?:(?:бадди|buddy)[\s,:—-]+\S|(?:создай(?:те)?|открой(?:те)?|покажи(?:те)?|найди(?:те)?|проверь(?:те)?|напомни(?:те)?|запиши(?:те)?|сохрани(?:те)?|прочитай(?:те)?|поищи(?:те)?|отправь(?:те)?|составь(?:те)?|расскажи(?:те)?|объясни(?:те)?|назови(?:те)?|включи(?:те)?|выключи(?:те)?|сделай(?:те)?|create|open|show|find|check|remind|save|read|search|send|explain)\b\s*[,;:]?\s+\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectLead();
}
