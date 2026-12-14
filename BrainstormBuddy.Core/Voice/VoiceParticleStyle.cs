namespace BrainstormBuddy.Voice;

public enum VoiceParticlePaint
{
    Solid,
    Gradient,
    Flow,
    Rainbow,
}

/// <summary>Two sRGB variants of a named color for readable particle lettering.</summary>
public readonly record struct VoiceParticleColor(uint OnDark, uint OnLight);

/// <summary>Appearance of particle lettering, used independently by explicit phrases and automatic captions.</summary>
public readonly record struct VoiceParticleStyle(
    VoiceParticlePaint Paint,
    VoiceParticleColor? Color,
    VoiceParticleColor? Color2,
    bool NewYear);

public sealed record VoiceParticlePhraseRequest(string Text, VoiceParticleStyle Style);
