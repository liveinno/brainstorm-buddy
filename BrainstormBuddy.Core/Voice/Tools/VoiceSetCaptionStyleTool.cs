using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Impl;

namespace BrainstormBuddy.Voice.Tools;

/// <summary>Changes the look of PCM-driven captions. Does not send text or control playback.</summary>
public sealed class VoiceSetCaptionStyleTool(
    Func<bool> canSetStyle, Func<VoiceParticleStyle, CancellationToken, bool> setStyle)
    : BuddyToolBase(StableId, FunctionName,
        "Style automatic speech captions in Omni for this session. Changes appearance only; never supplies caption text.",
        BuddyToolGroup.BuddyWindow, BuddyToolRisk.Low, BuildSchema()), IBuddyActorTool
{
    public const string StableId = "voice.set_caption_style";
    public const string FunctionName = "voice_set_caption_style";
    private const string VoiceOnly = "Caption styling is available in Omni only.";
    private const string Unavailable = "Start an Omni session in Symbols mode to style automatic captions.";

    private static JsonObject BuildSchema()
    {
        var properties = new JsonObject();
        VoiceParticleAppearance.AddProperties(properties, forCaptions: true);
        return Schema(properties, VoiceParticleAppearance.StyleKey);
    }

    public BuddyToolActor Actor => BuddyToolActor.Voice;

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(BuddyToolContext context, CancellationToken ct) =>
        Task.FromResult(context.Origin.Actor != Actor ? BuddyToolAvailability.Unavailable("voice-only", VoiceOnly)
            : canSetStyle() ? BuddyToolAvailability.Ok : BuddyToolAvailability.Unavailable("captions-inactive", Unavailable));

    public override Task<BuddyToolResult> ExecuteAsync(JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (context.Origin.Actor != Actor) return Task.FromResult(UnavailableResult(VoiceOnly));
        if (VoiceParticleAppearance.Parse(arguments, forCaptions: true, out var style) is { } error)
            return Task.FromResult(InvalidArgs(error));
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(setStyle(style, ct) ? BuddyToolResult.Success(new JsonObject { ["ok"] = true })
            : UnavailableResult(Unavailable));
    }
}
