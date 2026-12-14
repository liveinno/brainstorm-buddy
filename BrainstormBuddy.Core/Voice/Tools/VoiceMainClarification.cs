using System.Text.RegularExpressions;

namespace BrainstormBuddy.Voice.Tools;

internal static partial class VoiceMainClarification
{
    // Only a direct request to clarify the active Main LLM task. A model's task argument,
    // assistant audio, a bare acknowledgement or text read from a screen cannot become owner input.
    internal static bool IsExplicit(string? utterance) => utterance is { Length: > 0 and <= 6000 } &&
        Intent().IsMatch(utterance.Trim());

    [GeneratedRegex("""\A(?:(?:omni|омни|пожалуйста|please)[,\s]+)*(?:уточн(?:ение|и)\s+(?:к|для)\s+(?:(?:текущей|этой)\s+)?задач[еи]|добавь\s+(?:это\s+)?к\s+(?:текущей|этой)\s+задаче|передай\s+(?:основному\s+(?:агенту|ассистенту)|в\s+главный\s+чат)\s+(?:это\s+)?уточнение|(?:clarify|add|amend|update)\s+(?:this\s+to\s+)?(?:the\s+)?(?:current|running|active)\s+task|(?:tell|send)\s+(?:the\s+)?main\s+(?:assistant|agent)\s+(?:this\s+)?clarification)\s*[,;:–—-]?\s+\S""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Intent();
}
