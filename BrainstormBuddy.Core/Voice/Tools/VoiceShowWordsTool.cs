using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Impl;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>Visual response in the Omni window; never speaks, sends or persists text.</summary>
public sealed class VoiceShowWordsTool(Func<VoiceParticlePhraseRequest, CancellationToken, Task<bool>> show)
    : BuddyToolBase("voice.show_words", "voice_show_words",
        "Display a short visual phrase in Omni; do not use this tool for speech or automatic captions.",
        BuddyToolGroup.BuddyWindow, BuddyToolRisk.Low, BuildSchema()), IBuddyActorTool
{
    private static JsonObject BuildSchema()
    {
        var properties = new JsonObject
        {
            ["text"] = Prop("string", "Plain text, 1–48 characters in up to two lines."),
        };
        VoiceParticleAppearance.AddProperties(properties, forCaptions: false);
        return Schema(properties, "text");
    }

    public BuddyToolActor Actor => BuddyToolActor.Voice;
    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(BuddyToolContext context, CancellationToken ct) =>
        Task.FromResult(context.Origin.Actor == BuddyToolActor.Voice ? BuddyToolAvailability.Ok :
            BuddyToolAvailability.Unavailable("voice-only", "Particle text is available in Omni only."));

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (context.Origin.Actor != BuddyToolActor.Voice)
            return UnavailableResult("Particle text is available in Omni only.");
        var text = GetString(arguments, "text")?.Replace("\r\n", "\n").Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 48 || text.Count(c => c == '\n') > 1 || text.Any(c => char.IsControl(c) && c != '\n'))
            return InvalidArgs("Use 1–48 characters of plain text in up to two lines.");
        if (VoiceParticleAppearance.Parse(arguments, forCaptions: false, out var style) is { } error)
            return InvalidArgs(error);
        var request = new VoiceParticlePhraseRequest(text, style);
        ct.ThrowIfCancellationRequested();
        return await show(request, ct).ConfigureAwait(false) ? BuddyToolResult.Success(new JsonObject { ["shown"] = true })
            : UnavailableResult("Open the Omni window to display the phrase.");
    }
}
